# iOS sync access and staged StoreKit purchases

The sync buyout is a one-time, non-consumable purchase, not a sale of iCloud space. Local reading and encrypted backups remain independent of sync. For iCloud, S3 and WebDAV, iOS verifies the signed-in account, active device and source of access. A trial or lifetime unlock does not by itself confer paid official storage. Checking access never claims a trial. Desktop policy is independent.

## Release contract

- Default builds do not activate the purchase bridge. The iOS-only `EnableIosSyncBuyout` option defaults to false. It controls the native purchase bridge only, and requires the native account UI. Turning checkout off never authorizes a transfer. Never switch this on without server verification, domain/region, restore and refund acceptance.
- For a signed-in user the server supplies a product ID and matching account UUID from authenticated `GET /api/accounts/storekit`. Missing, disabled or mismatched configuration hides checkout. The localized price comes from StoreKit. App Store Connect must supply a non-consumable without Family Sharing for the app bundle. No App Store Connect keys belong in this repository.
- The purchase uses the current region's Libzora account identifier as Apple's appAccountToken. This is not Apple sign-in. The device sends only the decimal transaction ID to authenticated `POST /api/accounts/storekit/transactions`. The server independently verifies the transaction. Never grant access from a local receipt, price or cache.
- Purchase, restore, updates and pending deliveries share validation. A successful server acknowledgement precedes finish. Refunds trigger a fresh device-rights check; independent manual lifetime rights can survive a refund. Signing out, changing regions or renewing a session invalidates stale callbacks. No transfer to another Libzora account; log back into the original account/region and use the purchasing Apple Account to restore. A deleted account with an old purchase needs a reviewed recovery path before launch.
- Settings → Account → Restore Purchases is the only explicit App Store sync prompt. Foreground and relaunch retry unfinished deliveries without presenting authentication prompts. If confirmation is delayed, restore rather than buying twice.

The authenticated transaction response now includes `X-Libzora-StoreKit-Transaction-Id`
and `X-Libzora-StoreKit-Transaction-State` (`active` / `revoked`), projected in the
same account transaction as membership. A matching server revocation completes
delivery even when the device's receipt has not yet updated. Older servers retain
the conservative local-receipt path. Neither header is a synchronization grant.

## Transfer boundaries

Every iOS build verifies the active device against the current region's authenticated account service after waiting for the sync lock. A cached plan, a local receipt and iCloud readiness do not authorize a transfer. This also applies to background work, connection tests, enabling sync and downloading a missing book. The unlaunched China account region cannot purchase or sync in this mode; the client never redirects it to another region.

Observed sign-out, a changed session or loss of rights cancels queued and running work. A verified refund takes effect without waiting for a subsequent device refresh. This is cooperative cancellation, not rollback of a provider request already completed. No entitlement change clears credentials, books, backups or remote data. Local reading, import, backup and restore are not gated; a complete backup still requires every book body to be present locally.

The authenticated device response must identify the same account, region, active device and session at the standard endpoint. An active device and active feature rights are required for both plans:
- A permanent tier has no current feature deadline. Existing permanent grants may omit purchase-source flags or retain a historical trial date.
- A trial requires an explicit claim, a start time in the past or present and a live feature deadline no later than the original expiry. For current device replies, validate `trialDays` (1–30) against the claim interval and the current session. Full Beta also checks the matching Beta access response. The seven-day fallback applies only to legacy replies without `trialDays`. A trial offer or historical timed plan alone is not a claim. The same deadline applies to ongoing work, and queued operations revalidate before contacting storage. A verified upgrade to lifetime supersedes the trial deadline. No local grace period or automatic enrollment is added.

The isolated Full Beta service may also certify a paid Cloud functional source
in a fresh device response. The client binds that proof to the exact session;
`cloudProExpiresAt` and `independentTrialProExpiresAt` are kept separately and do
not promote arbitrary historical `pro` records or manual cloud capacity. Existing
independent trial access can survive the earlier cloud deadline. Raw membership
and StoreKit delivery responses cannot create that device proof.

Saved connections are bound locally to the Libzora account. Existing unbound settings remain on device but cannot auto-run until explicitly reviewed and saved. A different account cannot activate the original connection. A local-only disable or backup key change while disabled does not require a purchase and cannot change any provider fields. In offline mode use My → Backup & Restore. This form receives only booleans and a session generation, not a stored key or provider credentials. Both local operations still require onboarding consent.

## Required acceptance before enabling checkout

On an isolated sandbox with a matching signed build, check localized product/price, cancellation, Ask to Buy and approval, network loss before and after server commit, termination and redelivery, session change during payment, duplicate callbacks, restore on a second device, different account/region, revoked and manual-plus-revoked access. Verify sync enforcement for inactive devices and after refund, and uninterrupted local reading/backup. Check first-purchase submission, sandbox review routing, privacy disclosures, refund notifications and account deletion/recovery with the server team. No simulation here is an Apple transaction or an App Review decision.

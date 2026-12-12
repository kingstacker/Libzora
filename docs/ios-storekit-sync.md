# iOS sync purchase (staged, off by default)

The product is a one-time, non-consumable unlock of Libzora's own cross-device synchronization, **not** a subscription or a sale of iCloud space. Local reading and backups stay free. Storage and traffic are the user's responsibility. Existing time-limited S3/WebDAV rights continue until expiry; no new trial is offered. iCloud synchronization requires lifetime access.

## Release contract

- Default builds do not activate the purchase bridge. The iOS-only `EnableIosSyncBuyout` option defaults to false. It controls both the native purchase bridge and the execution gate, and requires the native account UI. Never switch this on without server verification, domain/region, restore and refund acceptance.
- For a signed-in user the server supplies a product ID and matching account UUID from authenticated `GET /api/accounts/storekit`. Missing, disabled or mismatched configuration hides checkout. The localized price comes from StoreKit. App Store Connect must supply a non-consumable without Family Sharing for the app bundle. No App Store Connect keys belong in this repository.
- The purchase uses the current region's Libzora account identifier as Apple's appAccountToken. This is not Apple sign-in. The device sends only the decimal transaction ID to authenticated `POST /api/accounts/storekit/transactions`. The server independently verifies the transaction. Never grant access from a local receipt, price or cache.
- Purchase, restore, updates and pending deliveries share validation. A successful server acknowledgement precedes finish. Refunds trigger a fresh device-rights check; independent manual lifetime rights can survive a refund. Signing out, changing regions or renewing a session invalidates stale callbacks. No transfer to another Libzora account; log back into the original account/region and use the purchasing Apple Account to restore. A deleted account with an old purchase needs a reviewed recovery path before launch.
- Settings → Account → Restore Purchases is the only explicit App Store sync prompt. Foreground and relaunch retry unfinished deliveries without presenting authentication prompts. If confirmation is delayed, restore rather than buying twice.

## Transfer boundaries

Enabled builds verify the active device against the current region's authenticated account service after waiting for the sync lock. A cached plan, a local receipt and iCloud readiness do not authorize a transfer. This also applies to background work, connection tests, enabling sync and downloading a missing book. The unlaunched China account region cannot purchase or sync in this mode; the client never redirects it to another region.

Observed sign-out, a changed session or loss of rights cancels queued and running work. A verified refund takes effect without waiting for a subsequent device refresh. This is cooperative cancellation, not rollback of a provider request already completed. No entitlement change clears credentials, books, backups or remote data. Local reading, import, backup and restore are not gated; a complete backup still requires every book body to be present locally.

## Required acceptance before enabling

On an isolated sandbox with a matching signed build, check localized product/price, cancellation, Ask to Buy and approval, network loss before and after server commit, termination and redelivery, session change during payment, duplicate callbacks, restore on a second device, different account/region, revoked and manual-plus-revoked access. Verify sync enforcement for inactive devices and after refund, and uninterrupted local reading/backup. Check first-purchase submission, sandbox review routing, privacy disclosures, refund notifications and account deletion/recovery with the server team. No simulation here is an Apple transaction or an App Review decision.

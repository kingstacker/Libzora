# macOS Sign in with Apple

Maintainer setup and validation checklist. The desktop account UI and account server
remain unchanged in their account-creation policy; this guide is not user-facing copy.

## Implementation boundary

- `Libzora.Platform.MacOS/MacOSAppleSignInProvider.cs` implements Core's existing
  `IAppleSignInProvider`. An Objective-C bridge in `Apple/LibzoraAppleSignIn.m`
  presents `ASAuthorizationAppleIDProvider` / `ASAuthorizationController` on the
  main queue, anchored to the current AppKit window.
- A fresh 32-character cryptographically random nonce uses the iOS alphabet.
  Apple receives its lowercase SHA-256 hex; `AccountService` receives the raw
  nonce, identity token, authorization code and only Apple's optional email/name.
  No client-generated username, entitlement or account is added.
- `Desktop.MacOS/Program.cs` registers the provider in `AppServices`;
  `MainWindow.Account.cs` passes it to the existing `AccountCenterView`.
  Windows/Linux omit the optional adapter. iOS still uses its existing Swift
  coordinator and managed bridge; no mobile behavior or Core contract changes.
- The app/helper retains the existing macOS 12+ baseline (Apple's authorization
  API itself starts at macOS 10.15). Native support requires the exact bundle identifier below and a
  signed `com.apple.developer.applesignin` array containing `Default`. Missing
  helper/entitlement hides the existing button. Apple cancellation returns null;
  failed authorization/missing credentials display localized failures without
  sending an account request. The OS still checks real provisioning during
  authorization: the capability check alone is not proof of valid provisioning.
- Controllers and callbacks are retained until completion, canceled on teardown,
  cleaned up once, and protected against late/duplicate callbacks. macOS 13+
  cancels the native controller; on older systems the delegate is detached and
  the late result is discarded because Apple provides no controller cancel API.
  Tokens, codes, raw nonces and Apple error details are never logged or persisted
  by this provider.

## Apple Developer and signing checklist (maintainer action)

These actions require the maintainer's Apple Developer account; code changes do
not enable the capability in Apple's backend.

1. In the paid Apple Developer team's Certificates, Identifiers & Profiles,
   enable **Sign in with Apple** on the explicit macOS App ID
   **`io.github.kingstacker.libzora`**. For continuity with iOS, configure it in
   the same team's Sign in with Apple group/primary App ID as
   **`com.kingstacker.libzora`**. Verify Apple returns a compatible subject for
   the same Apple ID; do not migrate/merge accounts by client-supplied email.
2. Regenerate the macOS development profile for local Apple Development testing
   and the appropriate macOS distribution/Developer ID profile for distribution.
   Preserve the existing iCloud and other capabilities. Download profiles through
   the maintainer's configured proxy; keep profiles and certificates outside Git.
3. Ensure the decoded profile permits the exact App ID and
   `com.apple.developer.applesignin = ["Default"]`. Embed the correct signed
   profile as `Libzora.app/Contents/embedded.provisionprofile`; sign with a matching
   team/certificate and put that entitlement on the main app executable/bundle,
   **not** on the widget or nested .NET/MCP executable/dylib signatures.
4. The existing macOS signing preparation script now copies this entitlement
   only when the supplied distribution profile explicitly authorizes it, and
   removes it from profile-less diagnostic/runtime entitlements. The existing
   `APPLE_ICLOUD_PROVISIONING_PROFILE` route still requires an iCloud-authorized
   distribution profile; this change does not introduce a new profile-selection
   workflow. A local development profile needs local signing, not that
   distribution-only validator. Do not claim the capability on an ad-hoc build
   as a substitute for an Apple-authorized profile.
5. On **each intended region's independently deployed server**, preserve existing
   `Server:Apple:Audiences` and add **`io.github.kingstacker.libzora`** if absent.
   For example, with iOS at index 0 and no other audience at index 1:
   `Server__Apple__Audiences__0=com.kingstacker.libzora` and
   `Server__Apple__Audiences__1=io.github.kingstacker.libzora`.
   Use an unused index if other audiences exist; never overwrite them or use a
   wildcard. Restart/redeploy through the server's normal reviewed process.
6. Confirm the team's existing Sign in with Apple key permits this App ID/group
   for authorization-code exchange/revocation. Keep `Server:Apple:TeamId`, `KeyId`
   and the protected `.p8` path valid; never copy a private key into this repo,
   logs, PR or client bundle. Retain Apple's private-email-relay configuration
   when testing hidden email.
7. Verify signatures and the effective entitlements on an isolated test bundle
   (`codesign --verify --deep --strict`, `codesign -d --entitlements :-`). Then
   use a real Apple ID to validate first-time creation, later login, linking an
   existing password account, and unlinking. Passwordless accounts must still
   set a password before unlinking. Check both regions without copying account
   sessions/data between them.

A free Personal Team or ad-hoc signature cannot establish that Sign in with Apple
is provisioned. Lack of a paid-team profile/real Apple ID leaves native positive
availability, authorization and server end-to-end tests outstanding. Use isolated
bundles/data; never install over or replace the maintainer's existing app.

## Offline regression commands

```bash
dotnet test tests/Libzora.Platform.Common.Tests/Libzora.Platform.Common.Tests.csproj -nodeReuse:false --filter FullyQualifiedName~MacOSAppleSignInProviderTests
dotnet test tests/Libzora.App.Tests/Libzora.App.Tests.csproj -nodeReuse:false -p:RunSlowTests=true --filter 'FullyQualifiedName~MainWindowPassesRegisteredAppleProvider|FullyQualifiedName~MainWindowWithoutProviderKeepsAppleEntryHidden|FullyQualifiedName~AppleCancellationAndFailureNeverSubmitAccountRequest|FullyQualifiedName~AccountCenterSupportsAppleSignInPasswordlessInitialPasswordAndUnbind'
python3 -m unittest discover -s tests/ScriptTests -p 'test_macos*signing*.py' -v
python3 -m unittest discover -s tests/ScriptTests -p test_macos_apple_signin_native.py -v
```

The native callback fixture compiles the production Objective-C bridge on macOS
and checks success marshaling, duplicate/late completion, Apple cancellation,
other errors, cancellation cleanup and missing entitlements without presenting
an Apple sheet. Managed fakes check nonce transport, malformed results,
cancellation, serialization, UI visibility and the unchanged account service.
These are not real-Apple end-to-end tests.

## Server compatibility review

The production server is a separate repository (`Libzora_server`), not the SQLite
protocol fixture in this client repo. Its Apple request DTO matches this client's
existing `AppleSignInRequest` / `AppleBindRequest`. Review of `AppleAccounts.cs`,
`AppleIdentity.cs`, `AccountDevices.cs`, `ServerOptions.cs` and `ServerHost.cs`
found no iOS/macOS-specific account-creation or device-platform branch:

- Login validates the requested region and the ordinary device information,
  verifies Apple's RS256 signature/issuer/expiry/subject/nonce and exact configured
  audience, then reuses or creates the existing region-bound passwordless account.
- First creation retains registration enablement/allowlist, verified Apple email,
  duplicate-email protection, registration blocks/network policy and rate limits.
  Existing logins retain account readiness/device blocks/device limits and session
  handling. Bind/unbind retain authenticated session checks and endpoint limits.
- Device `platform` is validated ordinary metadata, not an audience selector. The
  audience comes from the verified Apple token. The unchanged desktop identity
  service supplies its normal `macOS` platform/device/session values.
- Account email comes from verified Apple claims; client email/name are not trusted
  for creation. Unlinking still refuses passwordless accounts. The only expected
  deployment change is the **additional exact macOS audience** above, not weaker
  verification or a desktop-only account branch.

No server source/configuration was modified, and deployed audiences were not
inspected. This source review does not establish production configuration or
real Apple authorization behavior.

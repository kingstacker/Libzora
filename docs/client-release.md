# Libzora client release handoff

Build directly from the checkout, including local edits for development. The client needs no external Beta bindings. Run `python3 -I scripts/check-beta-config.py` to check the account origins, Worker hosts, R2 digests and Apple configuration offline. Desktop packaging selects Beta for prerelease versions and production for X.Y.Z. Raw desktop builds default to Beta even in Release unless explicitly compiled with `LibzoraProductionAccounts=true`.

Prepare Beta first. Beta and production are the only deployment environments. This command only generates a local plan:

```sh
python3 -I scripts/client-release.py plan --out "${TMPDIR:-/tmp}"/libzora-sandbox-plan.json
```

- Use [the iOS Beta recipe](ios-testflight.md) for Debug device builds and
  TestFlight. Both use the same Beta account service, private Beta R2 bucket,
  Apple sandbox purchases, and the explicit Beta CloudKit container. Direct
  development uses its Development database; TestFlight uses its Production
  database. They do not share CloudKit data. TestFlight export is internal
  only; public invitation access is a separate, server-controlled policy.
- Never replace a same-ID installation or migrate data as a side effect of
  packaging. Legacy QA binaries and isolated test fixtures are not release channels.
- Desktop Debug and prerelease packages use Full Beta by default on macOS,
  Windows and Linux. The executable pins the mode before opening any session.
  Normal development launches ignore account URL overrides. Mac Beta needs
  a matching profile for the Beta CloudKit container, which is not provided
  by an unsigned command-line build. A production-only profile cannot be used.
- To run local fixtures explicitly, use Debug with
  `-p:LibzoraDesktopFixture=true` and a separate test data root. It defaults
  to loopback, permits custom test endpoints but refuses the production host,
  and does not register official storage or CloudKit by default. The previous
  Mac QA flags remain available only to these isolated Debug fixtures.
  `python3 -I scripts/test-desktop-beta-modes.py` checks the executable
  policy without starting a GUI or contacting any Libzora service.
- No account backend, Worker, storage bucket, data, key or user session is
  switched by making this plan. Official cloud stays off in mainland China.

## Explicit production request and independent confirmation

Start from the exact reviewed, clean commit, and name the release channels,
including the previous stable desktop version for rollback:

```sh
python3 -I scripts/client-release.py plan --environment production \
  --version 1.2.3 --build 27 --channel desktop-stable \
  --channel ios-app-store-review --rollback 1.2.2 \
  --out "${TMPDIR:-/tmp}"/libzora-production-plan.json

python3 -I scripts/client-release.py confirm production "${TMPDIR:-/tmp}"/libzora-production-plan.json \
  --digest '<full SHA-256 from the plan>' --receipt "${TMPDIR:-/tmp}"/libzora-production-handoff.json
```

Read the plan's source SHA, version/build, fixed account VPS, Worker, storage
fingerprint, signing requirements, channels and rollback summary. The production
plan displays a SHA-256 bucket pin rather than its private name. The second command
requires the full typed phrase for that exact digest in a terminal and
rechecks the source, plan and expiry after the prompt (45 minutes). The
receipt is a local record only; it does not build or publish and is not
accepted as a deployment credential. No environment variable, pasted pipe
or `--yes` is a confirmation.

**Windows/macOS/Linux:** The stable GitHub workflow no longer runs from branch
or tag pushes. Explicit production dispatch requires the original plan JSON
and hash. `desktop-stable` is for the multi-platform workflow; the alternate
Windows workflow requires `windows-stable`. Before using either, create the
`client-production` environment with required reviewers, prevent
self-review, and disable administrator bypass. The publisher checks the
independent-reviewer rule before mutating. Review the exact workflow source,
artifact hashes, and planned tag in GitHub. [GitHub environment setup](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/manage-environments).
No repository environment is configured by this tool; existing development
prereleases are unchanged.

**iOS:** After approval and provisioning checks on a Mac, use the existing
`scripts/build-ios-testflight.sh --app-store VERSION BUILD OUTPUT_DIR --official-cloud`
for local production packaging only. The script refuses automatic upload
and pins the formal bundle and sandbox flag. It verifies the existing Apple
signing/profile requirements and statically inspects the actual IPA. The
artifact hash is separate from the source commit and plan hashes. iOS
TestFlight is not a production channel; choose the
approved IPA and App Store Connect action separately. Upload, internal
testing, App Review submission, Apple's approval and public release are not
the same action. No Apple action is performed by the plan tool.

## Before any production release

- Inspect effective release metadata and the exact signed artifact. Use
  `client-release.py scan-production` for unpackable archives. A desktop
  installer/disk image still needs its native signature and effective
  configuration verified after packaging. An archive scan is not signature
  verification, notarization, runtime proof, or approval.
- Stable packaging passes `LibzoraProductionAccounts=true` to compile in
  the fixed International account origin. The marked binary ignores account
  environment overrides and rejects alternate origins before login,
  membership and cloud control traffic. China remains local-only. The
  production session file is separate, signs in fresh, and never reads
  historical same-bundle sandbox credentials. Existing local book roots and
  self-storage settings stay put. An old self-storage profile bound to the
  sandbox remains paused until deliberately configured for the new account.
  Check this policy on the actual signed artifact before distribution.
- Production iOS will not deliver sandbox or Xcode StoreKit transactions to
  the production account verifier. Xcode can be tested only against an
  explicitly configured Debug fixture; dedicated R2 QA does not exchange
  Apple transactions. A TestFlight install is not production StoreKit
  verification. Use separately approved Apple sandbox testing for IAP.
- To suspend an issue, disable the official-cloud capability separately;
  hold on to the last stable signed packages. Desktop may roll back to those
  packages. iOS typically needs a new build and App Review. Never move sandbox
  accounts, keys, libraries or cloud records into production.

There is no production publishing command in this tool. No TestFlight,
tag push, release, account migration, or backend cutover has been performed.

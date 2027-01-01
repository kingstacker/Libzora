# Libzora Agent & Maintainer Guide

Instructions for human contributors and AI coding agents (Claude Code, Codex, Cursor, Copilot, etc.) working on Libzora.

## 1. Start here

- Read [`docs/code-map.md`](docs/code-map.md) to locate the files relevant to your task and consult its task-specific invariants and cross-platform validation guidance.
- Read [`CONTRIBUTING.md`](CONTRIBUTING.md) for the branch model and PR expectations:
  - **`dev`** is the integration and default branch. Development PRs target `dev`.
  - Personal, low-risk changes (such as copy, comments, small styling changes, or a single small bug fix) may be committed and pushed directly to `dev`.
  - Features, larger changes or refactors, any changes to CI workflows, dependencies (`*.csproj`, `Directory.Build.*`, `nuget.config`, or lockfiles), signing, or releases, and all agent- or bot-generated changes must start on a branch created from `dev` and be merged into `dev` through a PR.
  - Batch related small requests on one branch and in one PR instead of opening a separate PR for each request.
  - **`master`** is the protected release branch (stable release requires a separate manual dispatch of `.github/workflows/release.yml`; see [the release guide](docs/client-release.md)). Only merge `dev` into `master` when preparing a release.

## Current development scope (until the version is stable)

- **Defer Android work and Android-specific builds, tests, installation and screenshots.**
  Keep shared contracts compatible, but focus implementation and validation on the
  requested iOS / desktop targets. Resume Android work only when the maintainer asks.
- **Maintain Simplified Chinese (`zh-CN`), English (`en-US`) and Traditional Chinese
  (`zh-Hant`) only during development.** Preserve existing catalogs for the other
  languages without extending or retranslating them; complete those translations
  after the version is stable.
- The localization checklists below apply to these three active languages. Missing
  or outdated translations in deferred languages do not block development. Keep
  source keys, placeholders and catalog structure valid; do not claim deferred
  languages were updated or verified.
- This scope overrides broader platform/localization defaults below and in
  `CONTRIBUTING.md` / `docs/code-map.md`, but never relaxes security review,
  account-region isolation or validation for the targets being changed.

## 2. Architecture & layer rules

Project references point from consumers to their dependencies. The following is
a simplified layer order, with lower-level dependencies on the right; projects
may reference more than one lower layer:

```text
Desktop.{Windows,MacOS,Linux} → App → Reader → Application → Infrastructure → Layout → Core
Mobile.{iOS,Android,Desktop} → Mobile → Reader / Application / Infrastructure / Layout / Core
```

- `Libzora.Core`: domain models and contracts only. No UI, no I/O.
- `Libzora.Application`: orchestration services only. **Never** reference Avalonia, `Libzora.App`, or any platform head (enforced by tests).
- Platform-specific behaviour belongs behind a `Libzora.Core` contract and is implemented in `Libzora.Platform.*`.
- Keep source files **under ~800 lines**. When a `MainWindow` partial or service grows past that, split along its feature boundary into `TypeName.<Aspect>.cs` and update `docs/code-map.md`.
- **High-risk sync core**: `src/Libzora.Infrastructure/S3SyncService.Database.ApplyRemote.cs` is intentionally kept whole; do not refactor it without dedicated regression tests.

## 3. Security, encryption & privacy invariants

- **Never commit secrets or local machine data**: no API keys, tokens, passwords, signing certificates, provisioning profiles, real user databases, or personal paths/device UDIDs. Always inspect diffs before committing.
- Apple signing credentials may be stored in GitHub Actions Secrets for the maintainer-authorized automated release workflow. Keep local originals and offline backups protected. Never commit `.p12`, `.p8`, `.key`, private-key PEM data, passwords, or their encrypted/Base64 representations. Never include credential contents in Markdown, source code, issues, PRs, agent messages, logs, screenshots, or build artifacts. CI imports credentials into a temporary private keychain and directory, uses them only on trusted release events and reviewed refs, and removes them even on failure. Apple receives the CSR and signed application packages through its certificate, notarization, and TestFlight services.
- Before every commit, inspect the complete staged diff and file list, including binary files and renamed files, for secrets, local signing assets, unexpected execution, unauthorized network calls, and credential or user-data exfiltration. Before every GitHub push, review all commits being pushed and their complete diffs, especially workflows, scripts, dependencies, package sources, MSBuild events, application code, tests, and archive/upload paths. Resolve any finding before committing or pushing. A request to skip builds or tests still requires this security review.
- **PR & release CI security review**: before merging any PR into `dev` or `master`, review the full diff for malicious code, supply-chain tampering, and CI secret exposure — inspect `.github/workflows/`, `scripts/`, dependency/package-source changes (`*.csproj`, `Directory.Build.*`, `nuget.config`, lockfiles, MSBuild build events), and application/test code for hidden command execution, obfuscated payloads, unauthorized network calls, or exfiltration of user data/sync keys/env vars. Never introduce `pull_request_target` workflows that expose secrets to untrusted forks, never echo, exfiltrate, or archive CI secrets or temporary signing files (`$RUNNER_TEMP`, `.p12`, `.p8`, `.provisionprofile`, `APPLE_*`) into logs or artifacts, and verify external PRs target `dev` rather than `master`.
- **Zero-knowledge sync & backups**:
  - Sync keys remain protected on the user's device only — never upload them, write them to logs/backups/cloud paths, or add server-side key recovery.
  - Encrypted cloud object paths must not contain plaintext content hashes (use slow-derived, purpose-isolated HMAC naming keys). Preserve `LIBZORA-SYNC3` padding and protocol v6 read compatibility.
  - Full `.libzora` exports/imports must be encrypted and fully authenticated before replacing any local library data.
  - Account regions (CN / International) are strictly isolated: never copy, merge, or fall back across regions.
- **No sensitive/internal copy in public docs**: keep READMEs and user-facing pages focused on product features, installation, and usage — omit internal workflows or operational copy.

### Account environments and credentials

- Public API and upload Worker origins and CloudKit container identifiers belong in
  client source. Pin real R2 bucket names by SHA-256 digest only. Keep credentials,
  signing material and server secrets out of source and client bundles.
- Keep Beta and production sessions, entitlements, purchase receipts and official
  cloud data separate within each region. Never retry against the other environment
  or add a runtime environment switch. Preserve the server-side access checks.
- Beta uses `account-session-full-beta.json` and production uses
  `account-session-production.json`. Keep existing credentials readable only in
  their original scope when changing storage. On macOS these separate files
  currently share a local Keychain protection key. Do not delete or rotate it
  during a rebuild or upgrade.
- Preserve local books, reading progress, dictionaries and sync settings across
  builds. Never migrate account data or enable sync as a side effect of packaging.

## 4. Cross-layer checklists (common pitfalls)

- **Changelogs are maintained only when preparing a stable release**: ordinary
  feature, bug-fix and other development branches must not edit `CHANGELOG.md` or
  `CHANGELOG.en.md`, including adding `未发布` / `Unreleased` entries. Development
  builds and pre-releases neither maintain nor generate change notes, and missing
  changelog entries must not block them. On a dedicated stable-release preparation
  branch, summarize the actual changes merged since the previous stable release
  once, in matching version sections in both files. Preserve historical entries;
  incorporate any existing unreleased entries into that summary without losing
  them. Stable releases continue through `.github/workflows/release.yml` on
  GitHub Actions; development releases retain only build identification and
  download/checksum instructions, not a changelog.
- **Adding or changing a mobile/iOS preference**:
  1. `src/Libzora.Mobile/MobilePreferences.cs`
  2. `src/Libzora.Mobile.iOS/IOSNativeFrontend.Preferences.cs` (`NormalizePreferences`)
  3. `src/Libzora.Mobile.iOS/NativeUI/NativeBridge.swift` (`struct MobilePreferences`)
  4. `src/Libzora.Mobile/Localization/Strings.en-US.json` (and `Strings.backend.en-US.json` for backend `UiText` keys)
  5. Run `python3 scripts/check-ios-localization.py` (must report `0 errors`) and, on a Mac with Xcode, `bash tests/Libzora.Mobile.iOS.LogicTests/run-tests.sh`. If unavailable, record that iOS validation remains outstanding.
- **Adding or changing UI copy**:
  1. Desktop source: `src/Libzora.App/Resources/Strings.zh-CN.axaml`; English: `Strings.en-US.axaml`.
  2. Desktop-only translations: `scripts/desktop-localization/Strings.<language>.json`, then run `python3 scripts/generate-desktop-localization.py` (Traditional Chinese needs `pip install zhconv`; the generator keeps existing `Strings.zh-Hant.axaml` values if it is unavailable).
  3. iOS/Android: `src/Libzora.Mobile/Localization/Strings.<language>.json`.
  4. Website: `website/i18n/<language>.json`; legal pages use `<article data-legal="<language>">`.
  5. Run `python3 scripts/check-ios-localization.py`, `python3 scripts/check-desktop-localization.py` and `python3 scripts/check-website-localization.py`.
- **Editing `Libzora.Layout` (EPUB typesetting)**:
  - `ChapterContent.BodyText` offsets are the shared coordinate space for annotations, whole-book search, and TTS. Display-only transforms (casing, synthetic hyphens, list markers, ruby) must never shift source offsets.
  - Run `dotnet test tests/Libzora.Tests/Libzora.Tests.csproj` to verify pagination, selection, footnote, and typography regressions.
- **Editing `Libzora.Reader` (`NativePdfReaderHost` / `PdfReaderLayout`)**:
  - `PdfReaderLayout.Pages` holds full uncropped page bounds (for glyphs, highlights, links, and selection); `Frames` holds the visible clipped sheet (e.g. when auto-crop is active). Keep those distinct so selection/annotation coordinates stay exact.
  - Run PDF suites in both `Libzora.Tests` and `Libzora.App.Tests`.
- **Updating `MainWindow` or iOS UI**:
  - Destructive actions (such as deleting books from context menus) require a confirmation dialog.
  - Update `docs/code-map.md` whenever adding or splitting files.

## 5. Build, test & known gotchas

### Choose the build channel

Build directly from the current checkout, including pending edits for local previews.
The client no longer needs `private-beta.json`, `prepare-private-beta.py` or a
source copy with substituted endpoints. Keep release review and signing requirements
in [the release guide](docs/client-release.md).

| Request | Default action |
| --- | --- |
| “打开最新版” or “运行调试版” | Build and open the host desktop Debug executable using Full Beta. |
| “生成完整桌面版” or a desktop development package | Use the host packaging script with Release and a prerelease version such as `X.Y.Z-dev.N` or `X.Y.Z-beta.N` for Full Beta. |
| iOS device development or TestFlight | Use `scripts/build-ios-full-beta.py` and the [iOS signing guide](docs/ios-testflight.md). Both use Beta. Device Debug uses CloudKit Development and TestFlight uses Production in the Beta container. |
| Explicit stable desktop release | Use the reviewed GitHub Actions release workflow. A plain `X.Y.Z` selects production in desktop packaging scripts. |
| Explicit iOS App Store build | Follow the separate production signing and review process. Never promote a Beta artifact. |

- Raw desktop builds default to Full Beta even in Release. Production requires
  Release and `LibzoraProductionAccounts=true`. Never select production for a
  routine preview. Use `LibzoraDesktopFixture=true` only for explicit local Debug
  fixtures with isolated test data. Automated tests should use mock services.
- `AccountServerEndpoints.cs` fixes the International origins at
  `https://sandbox.libzora.org` (Beta) and `https://api.libzora.org` (production).
  Run `python3 -I scripts/check-beta-config.py` to check cross-platform configuration
  offline. Desktop publish runs `scripts/verify-desktop-channel.cs` to check the
  actual assembly channel and origins. Resolve any mismatch before delivery.

### Complete macOS desktop builds

1. After SDK and workload setup below, run `scripts/build-macos-release.sh` with
   a prerelease version, a fresh output directory and the host RID (`osx-x64`
   on Intel or `osx-arm64` on Apple Silicon). Check the self-contained app includes
   Calibre, MCP, MTP, WidgetKit, TTS and bundled plugins.
2. Keep the DMG. For a runnable `.app`, mount it read-only and copy the installer's
   `Contents/Helpers/Libzora.app` with `ditto` to the build output, then unmount.
   Avoid overwriting an installed copy. Verify `LibzoraAccountDeployment` in
   `Contents/Info.plist` and run `codesign --verify --deep --strict` on the app.
3. When asked to open it, check for an existing instance first. Quit it gracefully
   if needed, respecting unsaved work. Launch the exact new path and verify the
   running executable and visible window. A second launch can activate an old build.
4. Report the artifact path, channel, signing identity type and notarization status
   separately. State when the build lacks iCloud authorization or an actual login
   was not tested.

### SDK and validation

The .NET SDK and workload set are pinned in `global.json` (currently both
**10.0.405**, with SDK roll-forward disabled), selecting .NET runtime **10.0.16**
including the mobile Mono packs; Avalonia package versions are specified in the
project files (currently **12.1.1**). Run `dotnet --list-sdks` to check the available
SDKs and install the pinned SDK if missing. Before any build, run
`dotnet workload restore Libzora.sln` to initialize the pinned manifests without
installing mobile workloads. For iOS/Android, additionally run
`dotnet workload restore Libzora.Mobile.sln`; an older installed workload set can
override the SDK's patched Mono runtime. A repository-local `.dotnet`
installation is optional and is not present in every checkout.

Choose projects and tests according to the changed code and the requested target,
not just the host OS. By default, build the relevant project on the current
development platform; build other platforms when explicitly requested. Identify
all affected platforms and report those not verified. Documentation-only changes
do not require an application build unless requested. See the impact matrix,
test prerequisites and delivery rules in [`docs/code-map.md`](docs/code-map.md#跨平台验证与交付).

```bash
# Desktop (pick your host OS)
dotnet build src/Libzora.Desktop.MacOS/Libzora.Desktop.MacOS.csproj
dotnet build src/Libzora.Desktop.Windows/Libzora.Desktop.Windows.csproj
dotnet build src/Libzora.Desktop.Linux/Libzora.Desktop.Linux.csproj

# Core & UI test suites
dotnet test tests/Libzora.Tests/Libzora.Tests.csproj
dotnet test tests/Libzora.App.Tests/Libzora.App.Tests.csproj

# iOS localization; Swift logic tests need macOS and Xcode, but not a simulator
python3 scripts/check-ios-localization.py
bash tests/Libzora.Mobile.iOS.LogicTests/run-tests.sh
```

Known gotchas:
- **MSBuild `MSB4166` worker crash** during parallel builds/tests: pass `-nodeReuse:false` (and `-p:UseSharedCompilation=false` for iOS builds).
- **iOS simulator**: see [`docs/ios-native-frontend.md`](docs/ios-native-frontend.md). Use `iossimulator-arm64` on Apple Silicon and `iossimulator-x64` on Intel Macs. When updating an existing preview bundle without wiping books, use `tests/Libzora.Mobile.iOS.UITests/prepare-preview.py --preserve-data`.
- **Maintainer simulator previews**: builds installed or opened for the maintainer must show the maintainer's books and dictionaries. When the source folders are available, seed through the app's import pipeline; use the simulator RID appropriate to the host:

  ```bash
  python3 scripts/prepare-simulator-library.py \
    --simulator "<booted simulator UUID>" \
    --app "src/Libzora.Mobile.iOS/bin/Debug/net10.0-ios/<simulator-RID>/Libzora.Mobile.iOS.app"
  ```

  The default sources are `$HOME/Developer/books` and `$HOME/Developer/词典`; use `--books-root` and `--dictionaries-root` for other locations. If either source is unavailable, report that the maintainer preview could not be seeded rather than silently presenting an empty shelf as complete. This maintainer-specific requirement does not require other contributors to possess those collections. The script terminates the app, installs the build, imports missing books and dictionaries (identical books and same-name dictionaries are skipped, existing data is kept) and relaunches the app. Use `--no-install` to seed an already-installed build; repeat `--simulator` for several devices.
- **iOS physical device builds**: see [`docs/ios-development.md`](docs/ios-development.md). Incremental `ios-arm64` builds can miss signing top-level `libpdfium.dylib`, causing launch crashes — clean `ios-arm64` `obj`/`bin` before release/device builds and run `codesign --verify --strict` on the `.app`, `libpdfium.dylib`, and `PlugIns/LibzoraWidgets.appex`.
- **Windows self-contained debug builds**: publish with `--self-contained true` and sync into your test directory without deleting `data/` or `backups/`.

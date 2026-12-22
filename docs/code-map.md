# Code map

A file-level index for people and AI agents. Read this first, then open only
the two or three files a task actually needs. Design rationale lives in
[modular-architecture.md](modular-architecture.md); platform notes live in
[cross-platform.md](cross-platform.md) and [ios-native-frontend.md](ios-native-frontend.md).

## Repository layout

| Path | Contents |
| --- | --- |
| `src/Libzora.Core/` | Domain models and platform contracts. No UI, no I/O. |
| `src/Libzora.Layout/` | EPUB parsing (`IO/`), CSS hints (`MicroCss`), pagination and text composition. |
| `src/Libzora.Infrastructure/` | SQLite library, S3/WebDAV sync, backups, device scanning, networking. |
| `src/Libzora.Application/` | Application services and TTS coordination (`Libzora.ApplicationServices`). |
| `Sync/LocalSyncChanges.cs`, `Sync/SyncScheduleTarget.cs` | Desktop sync deadlines and shared target checks for delayed desktop/mobile requests. |
| `src/Libzora.Reader/` | Reader host adapters (`NativeReaderHost`, `NativePdfReaderHost`). |
| `src/Libzora.App/` | Avalonia desktop UI. `MainWindow` is split into partial files (below). |
| `src/Libzora.Desktop.{Windows,MacOS,Linux}/` | Desktop heads: composition root, platform wiring, packaging. |
| `src/Libzora.Mobile/` | Shared mobile logic used by every mobile head. |
| `src/Libzora.Mobile.iOS/` | SwiftUI native frontend plus the C# bridge (`NativeUI/`, `IOSNativeFrontend.*.cs`). |
| `src/Libzora.Mobile.Android/`, `src/Libzora.Mobile.Desktop/` | Other mobile heads. |
| `src/Libzora.Widgets/` | Home-screen / desktop widget rendering. |
| `src/Libzora.Platform.{Common,Windows,MacOS,Linux}/` | Platform services behind Core contracts. |
| `src/Libzora.AccountServer/`, `src/Libzora.McpServer/` | Account service and MCP server. |
| `src/Libzora.Tts.Sherpa/` | Local TTS engine. |
| `tests/` | xUnit suites, iOS logic/UI tests, script tests. |
| `docs/` | Design notes and operational guides. |
| `plugins/` | Sandboxed plugin sources shipped with the desktop app. |
| `scripts/`, `installer/`, `website/` | Build tooling, packaging, public site. |

Simplified reference direction (consumer → dependency):
`Desktop.* → App → Reader → Application → Infrastructure → Layout → Core`.
Projects can reference multiple lower layers directly; the mobile heads reference
`Mobile`, which references `Reader`, `Application`, `Infrastructure`, `Layout`,
and `Core`. See the `.csproj` files for the exact dependency graph.
`Application` must never reference Avalonia, `App`, or a desktop platform
assembly; a regression test enforces this.

## Localization

Every shipped language has its own file; there is no shared multi-language blob.
During development, maintain only `zh-CN`, `en-US` and `zh-Hant`; preserve the other
catalogs and complete their translations after the version is stable. Deferred
translation gaps do not block development. See [AGENTS.md](../AGENTS.md#current-development-scope-until-the-version-is-stable).

| Surface | Files |
| --- | --- |
| Shared desktop catalogs | `src/Libzora.App/Resources/Strings.<language>.axaml` — Simplified Chinese is the source, English is maintained by hand, and the other languages are generated. |
| Shared text boundary | `src/Libzora.Core/UiText.cs` — supported language list, system detection, normalization, `Get`/`Localize`. `src/Libzora.App/Localization/UiLanguageService.cs` swaps the Avalonia resource dictionary. |
| Desktop language pickers | `src/Libzora.App/MainWindow.Language.cs`, `MainWindow.axaml` (settings and onboarding). `LocalizedComboBox.cs` re-reads closed selector labels after a catalog swap because Avalonia snapshots the selected item's content. |
| iOS / Android | `src/Libzora.Mobile/Localization/Strings.<language>.json` plus `MobileUiTextCatalog.cs`; the native Swift frontend also loads the shared `.axaml` catalogs. |
| Website | `website/i18n/<language>.json`, loaded by `app.js`; `website/legal.js` switches the legal-page articles. |

Regeneration and validation:

```bash
python3 scripts/generate-desktop-localization.py   # desktop-only; zh-Hant needs `pip install zhconv`
python3 scripts/desktop-localization/auto-translate.py   # batched desktop translation; --merge-only writes maps
python3 scripts/auto-translate-website.py          # batched website translation
python3 scripts/auto-translate-legal.py --page privacy --language de-DE
python3 -I scripts/test-ios-localization.py
python3 -I scripts/check-ios-localization.py          # development: reports seven deferred languages' English fallbacks
python3 -I scripts/check-ios-localization.py --strict # required for stable release: no missing translations
python3 scripts/check-desktop-localization.py
python3 scripts/check-website-localization.py
```

`scripts/desktop-localization/Strings.<language>.json` holds desktop-only
translations keyed by the Chinese source; edit those files, then regenerate.

## Desktop `MainWindow`

`MainWindow` is one partial class spread across files grouped by feature. Name
pattern: `MainWindow.<Area><Aspect>.cs`.

### Reader

| File | Responsibility |
| --- | --- |
| `MainWindow.Reader.cs`, `MainWindow.Reader.*.cs` | Reader window assembly, chapters, hosts and shared lifecycle. |
| `MainWindow.ReaderInteraction.cs` | Reader state, records, small shared helpers. |
| `MainWindow.ReaderScripts*.cs` | JavaScript injected into the reader document (core, vertical, debug). |
| `MainWindow.ReaderHostSetup.cs` | Host/surface configuration, bundled fonts. |
| `MainWindow.ReaderContentExtraction.cs` | Static XHTML walking, footnotes, plain text. |
| `MainWindow.ReaderLayout.cs` | Layout application, scroll state, diagnostics. |
| `MainWindow.ReaderTocNavigation*.cs` | TOC navigation, locations, annotations, in-page search. |
| `MainWindow.ReaderToc.cs`, `MainWindow.ReaderToc.*.cs` | TOC panel (layout, rows, compact mode, markers, scroll bar). |
| `MainWindow.ReaderPaging.cs` | Page turns, continuous scroll, transitions. |
| `MainWindow.ReaderOpenTransition.cs` | Cover lift + paper crossfade reader open/close transitions. |
| `MainWindow.ReaderPageStats.cs` | Page counts, position, progress. |
| `MainWindow.ReaderToolbar.cs` | Toolbar menus (flow, animation, bookmarks). |
| `MainWindow.ReaderZenMode.cs` | Zen mode and window chrome. |
| `MainWindow.ReaderSelectionPopup.cs` | Selection action bar. |
| `MainWindow.ReaderHighlightPalette.cs` | Annotation inline underline style, color swatch palette, and card converters. |
| `MainWindow.ReaderImageZoom.cs` | Double-click illustration lightbox and zoom/pan overlay. |
| `MainWindow.ReaderFootnotes.cs`, `MainWindow.ReaderFootnotes.Media.cs`, `ReaderAnnotationCardLayout.cs` | Footnote/figure/table/annotation popovers and hover card layout math. |
| `MainWindow.ReaderBridge.cs` | WebView bridge message dispatch. |
| `MainWindow.ReaderFeatures*.cs` | Shortcuts, PDF navigation, tabs, bookmarks, whole-book search, progress slider and layout panel. |
| `MainWindow.axaml` (reader settings Popup), `MainWindow.ReaderFeaturesLayout.cs`, `ReaderAppearanceStyles.axaml` | Fixed top-right close and bottom reset; frequent typography first, always-created advanced typography in a collapsed expander. Preserve the shared prose/PDF/manga visibility boundary and preference autosave. UI regressions: `tests/Libzora.App.Tests/ReaderSettingsPanelTests.cs` (Slow). |
| `MainWindow.ReaderManga.cs` | Desktop manga mode detection, per-book preferences, direction/spread/crop/black-canvas controls. |
| `MainWindow.ReaderAi*.cs` | Embedding models, assistant panel, provider settings, chat and context building. |
| `MainWindow.ReaderTts*.cs`, `DesktopTtsEngine.cs`, `Application/Tts/TtsService*.cs`, `MainWindow.ReaderTtsFishModels.cs` | TTS navigation, controls, floating MENU settings panel, model management and sleep timer (`MainWindow.ReaderTtsSleep.cs`), desktop engine selection and playback; the reader More menu has no duplicate read-aloud settings entry, and the floating panel has no sentence-step buttons or preview-text caption; speed/volume changes update playback and persist without a footer. Manual page/chapter/scroll navigation restarts reading from the new visible position after a short settle delay (`CaptureReaderTtsForUserNavigation`). Fish Audio merges adjacent short sentences into one timestamped request, keeps the first spoken chunk sentence-sized, and warms the TLS connection when a book opens so playback starts sooner; sentence-sized highlight ranges come from the stream alignment, and a configurable look-ahead fills continuously; Fish Audio keeps up to eight upcoming segments queued when prefetch is enabled, waits briefly for startup audio (including a second successor after short headings), and lets cached audio bypass synthesis slots; rate-limited speculative requests release their slots promptly. Fish Audio credentials and custom voices are in the searchable Reading → Read Aloud Settings expander, using `FishAudioSettingsStore` and `FishAudioTtsEngine` in Infrastructure. |
| `MainWindow.ReaderTtsFeedback.cs`, `MainWindow.axaml` (`ReaderTtsErrorCapsule`) | Reader-local bottom-center error capsule, close/eight-second expiry, theme resources and live localization; startup exceptions stop/reset the session, while service errors preserve the terminal Error state and clear continuation/loading controls. Toolbar clicks always use saved settings to start or stop, including after failures/missing Fish keys; only the explicit secondary context/MENU entrances open the playback settings. Regressions: `ReaderTtsEntryTests.cs`; real macOS offline fixture: `tests/Libzora.Tts.DesktopPreview/` (synthetic EPUB and native AVAudioPlayer with generated silent WAVs). Mobile already starts directly and routes errors through its bottom toast (`ReaderSpeechEntryTests.cs`). |
| `MainWindow.KreaderValidation*.cs` | Debug-only Kreader validation and layout diagnostics. |
| `MainWindow.ReaderLinuxTextFallback*.cs`, `ReaderLinuxTextFallbackVerticalPage*.cs` | Linux plain-text fallback surface (render, paging, content, vertical page, input). |
| `MainWindow.ReaderNavigation.cs` | Return-to-library navigation and native menus. |
| `MainWindow.ReaderSeries.cs` | In-reader series volume switcher menu and end-of-book next-volume prompt. |

### Stage 3 (devices, dashboard, settings)

| File | Responsibility |
| --- | --- |
| `MainWindow.Stage3.cs` | Page switching, task spinners, toasts. |
| `MainWindow.Stage3Devices.cs` | Device discovery, connection state, caches. |
| `MainWindow.Stage3DeviceBooks.cs` | Device book list, selection, filtering, paging. Device list rows reuse the computer library's `bookRow` / `flatRow` styles in `App.axaml`: no per-row separators, rectangular hover/selection fill with unchanged text styling, and plain-click front-volume selection. Both lists keep a single higher-contrast rule fixed at the viewport bottom in list view. Regressions: `LibraryRowInteractionTests.cs`, `KindleLibraryLayoutTests.cs`. |
| `MainWindow.Stage3DeviceTransfer*.cs` | Send books to Kindle over USB or email. |
| `MainWindow.Stage3DeviceExport.cs` | Export and delete device books; batch imports keep one aggregate progress/result task rather than per-book history rows (`DeviceBatchImportTaskTests.cs`). |
| `MainWindow.KindleAnnotationSync.cs` | Kindle USB highlights, notes and bookmarks sync UI. |
| `MainWindow.KindleFullSync.cs` | Unified Kindle USB two-way sync, rechecking bookmarks/highlights/notes for newly shared books after transfer. |
| `MainWindow.KindleDiffDetails.cs` | Per-book Kindle sync difference details overlay shown from annotation and two-way sync confirmation prompts. |
| `MainWindow.Stage3ReadingMaterials.cs`, `.Actions.cs`, `.Kindle.cs`, `.Projection.cs`, `.BookDeletion.cs` | Collected highlights, bookmarks and notes; source/type filtering, proven dual-source display merging with selectable underlying records and distinct source badges, delete/export actions, coalesced page loads, cancellable Kindle text reads and version-checked persisted clipping reuse. Book headers use a quiet NotesHairline bottom rule (no rectangular fill) that switches to NotesEmphasis while the pointer is anywhere in the group or the row is selected, with hover cleared on scroll and page leave, and reuse `LibraryRowText_LayoutUpdated` ellipsis tooltips; explicit book deletion uses `SqliteBookLibraryService.Deletion.cs` to permanently clear related reading data in the same trash transaction while keeping ordinary shelf deletion unchanged. |
| `MainWindow.Stage3DeviceResources.cs` | Device fonts and dictionaries. |
| `MainWindow.Stage3Dashboard.cs` | Reading dashboard, diagnostics, library trash. |
| `MainWindow.Stage3ReaderAiSettings.cs` | Reader AI settings. |
| `MainWindow.Stage3SettingsS3*.cs`, `MainWindow.Settings.ICloud.cs` | S3 settings, connection profiles, local change tracking, sync runs; iCloud system-account/container readiness, foreground/manual recheck and action gating without replacing drafts or binding new accounts. |
| `MainWindow.Stage3SettingsApp.cs` | Language, Calibre detection, autosave. |
| `MainWindow.Settings.Proxy.cs`, `Libzora.Infrastructure/ProxyConnectivityService.cs` | Desktop `NetworkProxyBox` auto-check 3 seconds after typing stops, settings-save boundary, cancellable HTTPS probe, progress/result capsules and stale-result guards. Keep the existing persisted `Translation.GoogleProxyAddress` key compatible with old settings. |
| `MainWindow.Stage3SettingsResources.cs` | Local font/dictionary management; About opens the built-in legal viewer. |
| `MainWindow.Stage3SettingsPersist.cs` | Settings read/save and data-root migration. |
| `MainWindow.Stage3Backup.cs` | Encrypted backup export/import. See `AppBackupService.Files.cs` for book-file validation and `BackupCompletenessTests.cs` for on-demand and offline restore regressions. |
| `MainWindow.Settings.Storage.cs`, `StorageUsageService.cs` (Infrastructure), `ByteSizeFormat.cs` (Core) | Active-region storage breakdown, guarded reader-cache/log cleanup, and shared decimal base-1000 byte formatting. |
| `Stage3*ViewModels.cs`, `KindleBookCardViewModel.cs` | Device-side view models. |

### Library and window shell

| File | Responsibility |
| --- | --- |
| `MainWindow.axaml.cs` | Window construction, shared fields and constants. |
| `MainWindow.LibraryChrome.cs` | Icon, auto-hide scrollbars, chrome helpers. |
| `MainWindow.LibraryLifecycle.cs` | Initialisation, window events, cross-process DB watcher. |
| `MainWindow.LibraryView.cs` | Filters, UI refresh, book-card visual lifetime. |
| `MainWindow.LibraryTextToolTips.cs` | Computer-list title/author display flattens metadata whitespace; tooltips retain the original text and follow the arranged ellipsis after resize. Description tooltips bind the full description. Regressions: `LibraryTextToolTipTests.cs`. |
| `MainWindow.LibrarySelection.cs` | Selection, detail-pane animation, refresh. |
| `MainWindow.LibraryImport.cs` | File/folder import, format selection, conflicts. |
| `MainWindow.LibraryActions.cs` | Drag and drop, open, delete, rename. |
| `MainWindow.BookContextMenu.cs`, `MainWindow.BookContextMenu.Series.cs` | Context menu construction for single books and stacked series. |
| `MainWindow.BookMutations.cs`, `MainWindow.BookMutations.Series.cs`, `MainWindow.BookMutations.Batch.cs` | Favourite, reading status, collections, conversion, series management and batch metadata edits. |
| `MainWindow.LibraryDialogs.cs` | Confirmation, message and collection overlays. |
| `MainWindow.LibraryFiltering.cs` | Search, filters, view mode, pagination. |
| `MainWindow.LibrarySeries.cs`, `MainWindow.LibrarySeries.Selection.cs`, `MainWindow.LibrarySeries.Scroll.cs` | Series stack expansion, partial multi-select, keyboard navigation, horizontal drag/overscroll bounce, and front-volume promotion on the computer and device shelves. |
| `MainWindow.BookInteractions*.cs` | Card/grid pointer handling, rubber band, collection drag, detail actions. Shelf marquee starts include the blank top margin below toolbar/filters, not just row-aligned gutters (`LibraryMarqueeHitAreaTests.cs`). |
| `MainWindow.WindowChrome.cs` | Title bar, window-state animation, accessibility tooltips. |
| `MainWindow.Settings*.cs`, `MainWindow.Plugins.cs` | Settings page shell (expanders, search, persistence, Kindle email) and plugin UI. Settings and Account Center share the desktop `Grid.settingsPage` width cap. Both use 30-unit horizontal margins and shrink with the main pane. Settings scroll content, search and the sync action bar follow the same page width. Coverage: `SettingsTests.LayoutKeepsCategoriesAndS3ActionsWithinWindow`. |
| `LibraryViewModel.cs`, `BookCardViewModel.cs`, `SeriesShelfProjection.cs`, `BulkObservableCollection.cs`, `BookCollectionFolderViewModel.cs` | Library view models and series shelf projection. |

### Reflection editor

`BookReflectionEditorSurface` is a partial class split by responsibility:

| File | Responsibility |
| --- | --- |
| `BookReflectionEditorSurface.cs` | State, markdown projection and loading. |
| `.Toolbar.cs` | Formatting toolbar and image action buttons. |
| `.Blocks.cs` | Block view construction. |
| `.Images.cs` | Image selection, resizing and replacement. |
| `.Editing.cs` | Text edits, keyboard handling, paste and block splitting. |
| `.BlockUpdate.cs` | Block refresh and selection toolbar state. |
| `.Formatting.cs` | Bold, links and citation insertion. |
| `.Dialogs.cs` | Owner window lookup and dialog chrome. |
| `.Media.cs` | Image insertion and link/alt prompts. |
| `.TextModel.cs` | Inline styles and markdown parsing. |
| `.Types.cs` | Nested view and block-state types. |

## Service layer partials

Large services are split by responsibility so one change opens one file:

| Service | Files |
| --- | --- |
| `S3SyncService.AppPreferences.cs` | Device-local AI/email targets, portable preference groups and value-bound versions in encrypted v6 snapshots. Coverage: `S3SyncIntegrationTests.AppPreferences.cs`. |
| `S3SyncSettingsStore.AccountProfiles.cs`, `S3SyncService.State.cs`, `AccountService.Security.cs` | Verified-sync mobile hosts keep device-protected connection profiles by account, region, endpoint and build channel. `sync-backup-key.json` stores the device-local backup key with a read-only, same-region fallback to legacy settings. `AppBackupService` excludes account connections from portable imports and exports. Another account never inherits connection credentials. A purpose-isolated session digest requires manual resume after a new login, but survives ordinary app restarts. Sync state/baselines are partitioned by account and storage identity; portable restore resets all derived baselines. First enable and connection test require explicit library/key confirmation in the native bridge. Coverage: `tests/Libzora.Mobile.Tests/SyncBuyoutTests.AccountProfiles.cs`. |
| `S3SyncService.Database*.cs` | connection, snapshot, apply-remote (sync core), merge, dedupe, blobs, SQL, tombstones |
| `SqliteBookLibraryService.*.cs` | queries, import, mutations, trash, collections, file paths, readers, schema |
| `AccountCenterView.Confirmations.cs`, `AccountActionConfirmationWindow.axaml(.cs)`, `AccountClosureWindow.axaml(.cs)` | Desktop logout and device sign-out require an owner-centered confirmation; cancel, Escape and closing the dialog do not mutate accounts. Recheck account/region/endpoint/session after confirmation and under the service lock before logout or kick. The desktop closure label is “注销账号”; retain typed confirmation, password/Apple reauthentication and the existing close protocol token. Tests: `AccountActionConfirmationTests.cs`. |
| AccountService.Deletion.cs, DeletionReceipts.cs (Infrastructure), AccountDeletion.cs, AccountRemovalText.cs (Core), NativeAccountSecurity.swift, AccountClosureWindow.axaml | Separate regional, opt-in deletion from permanent deactivation. Recheck session and policy before submit. Retain protected, device-local receipts across sign-out for explicit status checks. Tests: AccountSecurityRegressionTests.cs, AccountCenterTests.cs, NativeRegistrationTests.swift. |
| `AccountService.cs`, `AccountService.Registration.cs`, `AccountService.Email.cs`, `AccountService.Apple.cs`, `AppleCredentialIdentifierStore.cs`, `AccountService.Security.cs` (Infrastructure), `AccountRegistration.cs` (Core), `AccountAvatarStore.cs` (Infrastructure) | Region/endpoint-bound two-step registration: begin/resend remain anonymous. `PendingRegistrationStore.cs` retains only the latest protected, expiring continuation per region outside library data, scoped to this installation, endpoint and re-entered email. Resume is explicit, without sending mail or retaining passwords or codes; only confirmed, email-verified sessions are persisted. `SignInAsync(register: true)` fails closed against legacy immediate-registration servers. Account requests carry the current UI language in `Accept-Language`; code validation accepts new six-digit codes and already-issued eight-digit codes, while expiry hints defer to the server's email rather than claiming a fixed validity. `AccountRegionPaths.cs` / `AccountSessionStore.cs` default pristine installations to International without rewriting saved regions; existing root libraries retain their historical China selection when no valid selection was saved; `AccountAvatarStore.cs` persists device-local per-user tree avatars strictly isolated by region (`account-avatars.json`); regression coverage: `tests/Libzora.Tests/AccountRegionDefaultsTests.cs`, `tests/Libzora.Tests/AccountAvatarStoreTests.cs`. |
| `AccountService.Proxy.cs`, `AccountService.SignOut.cs`, `AccountModule.cs`, `MainWindow.Account.cs` | Desktop account and official-cloud HTTP transports share the configured software proxy, falling back to the system proxy when empty. The network switch gates startup checks and account actions; disabling it cancels background refresh, and local sign-out remains available without remote revocation. The account page presents the saved session before background validation, with cancellation on sign-out, region switch and deactivation. Regression coverage: `DesktopAccountServiceFixesTests.cs`, `AccountCenterDesktopBetaTests.cs`. |
| `NativeUI/NativeAccountAvatar.swift`, `IOSNativeFrontend.AccountAvatar.cs` | Signed-in iOS account header opens a 12-tree picker, reflected in the profile entry, with the same order and 3× artwork rendered from desktop `AccountTreeAvatarView`. Restores the normal Libzora placeholder rather than claiming an Apple profile photo is available. The bridge accepts bundled IDs only, validates the active account/region/session, and shares `AccountAvatarStore` for on-device persistence; no account or avatar network requests. |
| `AccountCenterView.Registration.cs`, `AccountCenterView.Security.cs`, `Mobile/Views/AccountPage.Email.cs`, `AccountCenterView.Region.cs`, `AccountCenterView.Membership.cs`, `AccountCenterView.Avatar.cs`, `AccountCenterView.PasswordVisibility.cs`, `AccountAvatarCatalog.cs`, `AccountTreeAvatarView.cs`, `AccountTreeAvatarView.Species.cs` (desktop), `Mobile/Views/AccountPage.Registration.cs`, `NativeUI/NativeRegistrationPolicy.swift`, `NativeUI/NativeAccountAuth.swift` / `NativeAccountFields.swift` / `NativeAccount.swift` | Registration form → six-digit email code (also accepts already-issued eight-digit codes during upgrades), expiry countdown and resend cooldown; both desktop `AccountCenterView` and the native iOS signed-out page place the code input and send/resend action inline (invalidating the pending code while keeping resend cooldown on credential edits), with the native page using a masthead, the same native segmented Liquid Glass slider as the shelf's quick filters (tap/drag transitions), a region menu with native selection state and equal text gutters, and one inset field card. `NativeAccountFields.swift` shares readable prompts, focus fills and press feedback while respecting the UI-font preference; the wordmark uses system typography. Password and Apple action titles share `NativeAccountActionTypography` (17pt, semibold, active UI font); the custom Apple button keeps the original padded artwork in `Assets.xcassets/AccountAppleLogo.imageset` and calls the unchanged native authorization coordinator. The artwork is Apple-owned under `Assets/SignInWithApple-LICENSE.txt`, not the repository's license, and must not be published as a standalone asset; desktop account center also renders centered tier placeholders and a 12-tree local avatar picker (`AccountAvatarTests.cs`). Desktop `AccountCenterView` follows regional availability (`AccountAvailability.IsAccountAvailable` / `IsRegistrationAvailable`): International enables inline email registration and sign-in via the existing `/api/accounts/*` endpoints, retaining the full form after code sending and showing verification and return-to-edit actions in place without resetting server cooldown. Desktop international registration shows a closed-beta notice. Desktop registration orders username → email → password → confirmation → email code; there is no separate continue-code row. Explicit submission with email and the original code can resume a device-protected pending registration after reopening, without implicitly sending another email. China keeps sign-in/registration closed and opens an unavailable modal dialog (`MainWindow.ShowAccountNoticeAsync`) on account entry, region selection or auth attempts. Failed region configuration restores the actual account region and preserves its explicit error. Desktop sign-in and registration use compact labeled fields with a single email-code label; their in-field password toggles expose localized action names and native toggle state, preserving text/caret/selection and resetting to masked on form changes, submit cleanup and deactivation. `PasswordVisibility` stores positions only, never a second password copy. Regressions: `AccountCenterRegionTests.cs` and `AccountCenterRegistrationTests.cs`. Shared mobile `AccountPage` and native iOS `NativeAccountAuthView` follow the same regional availability (`AccountAvailability.IsAccountAvailable` / `NativeAccountRegionPolicy` + bridge region checks in `IOSNativeFrontend.Settings.cs`): International opens sign-in and email registration in Debug and Release without dev/env switches, while China shows the unavailable modal notice and blocks authentication requests. Windows `LIBZORA_ACCOUNT_PREVIEW=1` bypasses the single-instance activation only in Debug, so launch from a fresh publish directory for isolated data. Real-server iOS tests require read-only `LIBZORA_TEST_OUTBOX_CHINA` / `LIBZORA_TEST_OUTBOX_INTERNATIONAL` directories and read only newly delivered JSON mail after submission. Tests: `AccountRegistrationTests.cs`, `AccountCenterRegistrationTests.cs`, `AccountRegistrationUiTests.cs`, `NativeRegistrationLogicTests.swift`, `NativeRegistrationTests.swift`; the native UI fixture `IOSNativeFrontend.RegistrationPreview.cs` is Debug-only and memory-only (`--libzora-test-registration`). |
| `Libzora.Platform.MacOS/MacOSAppleSignInProvider.cs`, `Apple/LibzoraAppleSignIn.m`, `Apple/build-apple-signin.sh`, `Desktop.MacOS/Program.cs`, `AppServices.cs`, `MainWindow.Account.cs` | macOS AuthenticationServices authorization with the existing Core provider, iOS-compatible SHA-256 nonce and native window anchor; entitlement/bundle-aware availability, cancellation and once-only callback cleanup. Desktop `AccountCenterView` renders the unmodified Apple logo (`Assets/Icons/apple-logo-black.png`, under `src/Libzora.Mobile.iOS/Assets/SignInWithApple-LICENSE.txt`) beside the mode-aware Apple login/sign-up label. Apple authorizations use a single-use server challenge. Binding and unbinding require the current password and replace the session. macOS checks protected Apple identifiers on startup, activation and revocation. Legacy sessions without authenticated endpoint ownership require sign-in again. Profile-authorized entitlement preparation: `scripts/prepare-macos-icloud-signing.py`; setup and outstanding real-Apple checks: [macOS Sign in with Apple](macos-apple-signin.md). Regressions: `MacOSAppleSignInProviderTests.cs`, `AccountCenterAppleSignInTests.cs`, `test_macos_icloud_signing.py`, `test_macos_apple_signin_native.py`. |
| `AccountCaptcha.cs`, `AccountService.Captcha.cs`, `AccountCaptchaPresenter.cs`, `NativeUI/NativeAccountCaptcha.swift` | Password login/email actions only react to server CAPTCHA errors. Same-endpoint isolated WebView, bounded single retry, no persistent proof, and region/endpoint/session checks before resubmission. Desktop/Android reuse the Avalonia WebView; desktop enables ephemeral storage on all three heads, allows only the exact challenge page and Turnstile frame origins, and reads proof only from the challenge origin. Missing or invalid page scripts fail immediately instead of waiting for the five-minute challenge timeout. iOS uses an ephemeral WKWebView and typed bridge failure/cooldown metadata. `AccountCaptchaTests.cs` covers retry, cancellation, stale scope and server `Retry-After`. The production PostgreSQL server owns all verification and mail limits; the SQLite protocol fixture stays offline. |
| `AccountService.Status.cs`, `InFlightQuery.cs`, `OfficialCloudHttpPool.cs` | Local UI status uses an atomically published immutable snapshot; natural expiry still takes the locked invalidation path. Cloud and device reads share only in-flight work for the exact account/region/origin/session generation, with independent caller cancellation and no completed authorization cache. Official Worker/R2 connection pools live with the account service and its proxy, with isolated test handlers. |
| `OfficialCloudProviderFactory.cs`, `OfficialCloudQaObjectStore*.cs`, `S3SyncService.Snapshots.cs` | A sync-run-only, server-verified capability seeds the object store and upload limit. Immutable blobs may use create-only after a complete listing; mutable snapshot ETags remain mandatory. Local known-uploaded keys are storage-identity scoped, invalidated before cleanup or after a missing remote baseline, and never serialized into snapshots. Official reads use six slots, uploads two; routine listing-heavy maintenance runs daily, explicit terminal purge immediately. |
| `AccountService.OfficialCloud.cs`, `AccountCenterView.OfficialCloud.cs` | The client does not collect or report official-cloud performance samples. Account authorization and quota checks are independent of object transfer and server operational statistics. Regressions: `OfficialCloudQaObjectStoreTests.RoundTrip.cs`, `AccountCenterOfficialCloudTests.cs`. |
| `OfficialCloudStorage.cs`, `AccountService.OfficialCloud.cs`, `AccountCenterView.OfficialCloud.cs`, `NativeUI/NativeCloudPeriodUsageRows.swift` | International account page reads authenticated official cloud capacity and optional membership-period PUT/GET/HEAD/LIST/DELETE request counters plus Worker-transferred ciphertext bytes; it does not enable sync or read other providers. Cloud capacity and period usage remain immediately below the membership plans, never in the account header. Missing or invalid usage never becomes zero or changes entitlement. International total download traffic is unlimited; security rate limits remain. Available bytes subtract used and reserved upload bytes. Display server-reported trial days (seven only for older replies). Desktop Full Beta shows account-bound beta status, explicitly claims the matching advertised trial, and exports a standard encrypted archive through the read-only cloud export service. A claim requires official-cloud trial capability and matching membership/beta trial days; it never enables sync. Region changes expose the existing clean restart action. Cancellation and account/endpoint/session checks discard late replies. Desktop exposes iCloud and official cloud only after the same international Full Beta session returns `betaState=internal`. `MainWindow.Settings.OfficialSync.cs` uses the account network permit and resets the picker when the session changes. `SyncBuyoutSession` rechecks internal access before enable or transfer, in addition to live device and provider entitlement checks. Saved cloud profiles pause when hidden; desktop S3/WebDAV stay available without an account. The compact official form omits personal-storage credentials and transport tuning. The iCloud panel shows its current readiness and one setup hint when ready, including the existing CloudKit account and region requirements. On macOS, use the application quit path for a region restart so the instance lock is released. Tests: `OfficialCloudDesktopBetaTests.cs`, `OfficialCloudSyncPickerTests.cs`. |
| `OfficialCloudWorkerUpload*.cs`, `SyncTransferProgress.cs`, `OfficialCloudChangeListener.cs`, `AccountService.OfficialCloudUpload.cs`, `S3SyncService.OfficialCloudUpload.cs` | Shared, opt-in upload transport, per-book byte transfer progress reporting (`SyncByteProgressScope`, `SyncProgressReadStream`, `ProgressByteSliceContent`), and foreground SSE change notification listener (`GET /api/cloud-sync/events`, ignoring self-device snapshot echoes). The sync engine prepares existing authenticated SYNC1/SYNC3 ciphertext. Resume keeps only that ciphertext, operation metadata and fingerprints in an app-private backup-excluded cache; the caller must retain the matching operation handle. VPS requests carry small authenticated metadata only, while exact trusted Worker origins get ciphertext and a narrow part ticket, never account credentials. Authenticated Worker 204 receipts allow direct completion; only ambiguous transfers/not-ready completion reconcile with upload status. The account-bound control plane still verifies publication and its strong ETag. Signed downloads, provider registration and scheduling are not enabled by this seam. |
| `OfficialCloudQaProviderFactory.cs`, `OfficialCloudQaObjectStore*.cs`, macOS `Program.cs` | The isolated macOS Debug QA profile alone registers a separately named Custom provider: explicitly enable QA with `LIBZORA_ENABLE_OFFICIAL_CLOUD_QA=1` and a distinct 32-character UUID in `LIBZORA_OFFICIAL_CLOUD_QA_PROFILE`. It uses profile-scoped configuration, lock, cache and secret protection. Authenticated list/HEAD and optimistic versions come from sandbox; signed reads only go to the exact QA R2 bucket, and Worker receives only ciphertext. After choosing QA, explicitly save the sync key and connection before syncing. No effect on other profiles, iOS or Release; the retired provider stays retired. |
| `ReaderDataService.*.cs` | annotations, layout, stats, non-destructive SHA-256 history/reimport resolution (`.StatsIdentity.cs`), durable completion/migration (`.Completion.cs`), index, embeddings, search |
| `ReadingTimeSlice.cs`, `ReadingActivityClock.cs` (Core), `ReadingTimeSyncTracker*.cs` | shared activity/listening clocks, UTC day splitting, accumulator and grow-only visual/listening counters, including backward-compatible listening migration |
| `EpubReaderPreparationService.*.cs` | toc, navigation, chapter titles, duplicate cover normalization, index cache, extraction, XML, sanitizer, footnote-container detection |
| `PluginBridge.*.cs` | dispatch, content, AI, network, decode |
| `EpubTranslationService.*.cs` | translate, retry, render, documents, text tools, cache, types |
| `PinyinBookService.*.cs` | generate, annotate, AI review, documents, cache, types |
| `TtsService.*.cs` | startup, control, run, pipeline, lifecycle, multilingual punctuation pauses (`.Pauses.cs`), and cancellable look-ahead (`.Buffer.cs`); Core helpers live under `src/Libzora.Core/Tts/` (`ITtsNetworkMonitor`, `TtsLanguageDetector`, `TtsPunctuationMapper`, `TtsPauseCalculator`, `TtsSsmlBuilder`, `TtsPcmSilence`); offline scheduling comparisons use `scripts/measure-tts-startup.py` and `tests/Libzora.Tts.Benchmarks/` |
| `KindleAnnotationSyncService*.cs`, `KindleAnnotationBookTextCache.cs`, `KindleAnnotationClippingTextResolver.cs`, `KindleBookTextService*.cs` | annotation reconciliation, exact-ID/point bookmark merging and repair (`.Bookmarks.cs`, `.BookmarkPositions.cs`), read-only exact-position matching for reading-material cards (`.ReadingMaterials.cs`), paragraph-bounded/image-safe bookmark anchors, shared bounded/single-flight text cache and exact-edition display reuse; write plans always read fresh text |
| `KindleDeviceIndex.cs`, `KindleScanCacheStore.cs`, `KindleAnnotationReadCache.cs` | cross-machine device-root metadata index (`libzora-index.json`), local device scan cache, and bounded read-only clipping/annotation database parse cache |
| `ReaderContentPosition*.cs` (Core), `ReaderContentPositionJson.cs` | page-independent text/image positions and backward-compatible original-text evidence, persisted without new database columns |
| `Libzora.Platform.MacOS/MtpKindleDeviceService.*.cs`, `Mtp/LibMtp.cs`, `Mtp/MtpDeviceSession.cs` | MTP books/resources/annotations, process-wide serialized discovery/session access, failure backoff and native-load diagnostics. Debug dependencies are prepared by `scripts/prepare-macos-mtp-debug.sh`; the native builder disables optional MTPZ and rejects nonportable dylib dependencies. `scripts/macos/libmtp-session-cleanup.patch` prevents failed opens leaking claimed USB interfaces. Managed regressions: `MacOSMtpDetectionTests.cs`; native dependency and opt-in real-device regressions: `tests/Libzora.Platform.Common.Tests/MtpNativeProbe/`. See [macOS Kindle MTP](macos-kindle-mtp.md). |
| `LibzoraMcpTools.*.cs`, `McpToolCatalog.cs`, `McpSettingsReader.cs` + `McpResults.cs` | library, collections, content, devices, validation, pagination, dynamic permissions and result records |
| `McpRuntimeCoordinator.cs`, `McpProcessHost.cs`, `MainWindow.McpSettings.cs`, `MainWindow.McpRuntime.cs` | desktop-owned local HTTP MCP lifecycle, process health, settings and client configuration |
| `NativePdfReaderHost.*.cs` + `PdfReaderLayout.cs` | interaction, annotation callouts, search, rendering, pointer, layout, view, auto-crop, dark coloring |
| `NativeReaderHost.*.cs` | navigation, configuration, scrolling, bounded multi-chapter continuous runways (filling the viewport across short webtoon/continuous chapters), reversal/overflow-safe handoffs and committed-position guards (`.ContinuousScroll.cs`), annotations, search, content, page counts, layout, rendering, images, pointer, selection, capture |
| `NativeReaderChapterContentCache.cs`, `NativeReaderHost.CacheWarmup.cs` | Bounded in-memory LRU of font-independent ordinary chapter parses and a two-chapter resume/neighbor opening-window prewarm; only content-addressed EPUB roots, no expanded footnotes, and no cache pollution from whole-book pagination. |
| `NativeReaderHost.PaginatedPreload.cs` | Host-local paginated prose window (16 MiB estimated retained budget), keyed by source, TOC, layout and fonts, with worker adoption and cancellation. iOS prepares a next prefix and full previous layout; desktop (`MainWindow.Reader.Hosts.cs`) keeps one adjacent chapter installed on its hidden host and prepares the other in full. Tests: `ReaderTransitionTests.cs`. |
| `NativeReaderHost.Rendering.cs`, `NativeReaderHost.Images.cs` | iOS webtoon avoids synchronous decoding of offscreen panels and warms eligible neighbor-chapter edge images in the existing byte-bounded decoded cache. Ordinary page, zoom, chapter seams and progress semantics remain unchanged. |
| `NativeReaderHost.ScrollRendering.cs`, `NativeReaderScrollTileCache.cs` | iOS opt-in, byte-bounded transparent scroll tiles (continuous prose and unzoomed webtoon, falling back when zoomed) composited at the exact live scroll offset; visual-only cache invalidation, adjacent-tile prewarming, and current-pixel snapshot fallback. |
| `ReaderTouchSelection.cs`, `ReaderTouchSelection.Paging.cs`, `ReaderPage.TouchSelection.cs`, `NativeSelectionHandles.swift` | iOS selection: hit-test painted bands and drag captured endpoints on the renderer surface; native overlay draws adjustable grips. An edge dwell continues within a chapter or between PDF text pages. Prose keeps chapter offsets, PDF keeps page-local ranges and disables cross-page markup. Tests: `ReaderLongPressSelectionTests.cs`. |
| `NativeReaderHost.ChapterDrag.cs`, `ReaderPage.Input.cs`, `ReaderPage.Paging.cs`, `ReaderTransitionPlayer.cs` | iOS prose: paint-only prepared-neighbor drag for Push/Curl (one transient sheet, ≤24 MiB), release-time navigation and normal cold fallback. Single-pass outgoing paper/ink snapshots preserve safe-area offsets. TOC fragment groups in `ReaderPage.Navigation.cs` are rebuilt on TOC replacement. Tests: `ReaderPageTransitionTests.ChapterDrag.cs`, `ReaderTransitionRenderingTests.cs`. |
| `NativeReaderHost.PaginatedRendering.cs`, `NativeReaderPagePixelCache.cs` | Desktop opt-in, current/adjacent prose page or spread pixels (three viewports, 32 MiB retained budget); 600 ms idle neighbour prepaint without changing progress, shared visual-revision invalidation and warm snapshot reuse. Large HiDPI frames, manga and scroll retain the original painter. Tests: `NativeReaderPagePixelCacheTests.cs`, `ReaderPaginatedPixelCacheTests.cs`. |
| `SyncBuyoutSession.cs`, `DeviceMembershipService.CloudSubscription.cs`, `S3SyncService.cs`, `IOSMobileHost.cs` | iOS requires a current-device trial/lifetime proof, or the Full Beta server's independently verified paid Cloud feature source. Raw/legacy Pro, a manual storage quota and copied DTOs never grant access. Cloud and independent trial deadlines stay distinct; checkout remains independent. Regression suites: `SyncBuyoutTests.cs`, `CloudSubscriptionAccessTests.cs`. `scripts/check-purchase-cloud-contracts.py --server-root <explicit-server-checkout>` checks Beta origins, bucket and transaction receipt headers offline without checking the unlaunched production Worker. |
| `MobileReaderCacheWarmup.cs`, `MobileReaderWarmupCatalog.cs`, `IOSNativeFrontend.ReaderCacheWarmup.cs` | Versioned idle/import preparation across the local library and one-time system-font discovery, refilling a bounded deduplicated worker; recent-reading chapter windows only, paused/drained before foreground reading, cache clearing and restoration. |
| `XhtmlChapterLoader.*.cs` | flow, inline, blocks, footnotes, plain footnotes, external plain footnotes, plain figures, targets, links |
| `S3SyncService.*.cs` | settings, sync entry, versions, state, snapshots, cleanup, download, encryption |
| `UpdateService.cs`, `UpdatePackageDownloader.cs` | release metadata, bilingual note separation, proxy configuration, mirror probing, resumable range downloads, SHA-256 verification. Changelogs are maintained only on stable-release preparation branches and read by `.github/workflows/release.yml` for stable releases. Development builds do not read or generate changelog entries; their update manifests have empty `body` / `body_en`, and their GitHub pre-release pages retain only build identification and download/checksum instructions. Regressions: `scripts/test-release-workflow.mjs`, `UpdateServiceTests.cs`. |
| `WpdKindleAccess.*.cs`, `WpdNativeEnumeration.cs` | devices, resources, annotations, books, shell items, and reusable native WPD batch enumeration/transfer session |
| `KindleDeviceService.*.cs` | detection, books, cache, transfer, resources, annotations, files, native |
| `HorizontalComposer.*.cs` | line breaking, Knuth-Plass, line placement, line justification and runs, images, tables |
| `GlyphShaper.cs` + `GlyphShaper.Variants.cs` | HarfBuzz shaping, system font loading, paired Latin/monospace and true Bold/Italic variants |
| `ReaderPage.*.cs` (Mobile) | navigation (request generations and exact chapter matching), position, input, one-to-one held-finger tracking with release-only enhanced time-based inertia and serialized page/chapter turns (`.Input.cs`, `.Paging.cs`, `MobileReaderScrollPhysics.cs`), iOS display-synchronized inertia and coalesced scroll chrome with exact pause/exit progress (`.Scroll.cs`), selection, footnote/figure detours, floating figure/table card previews (`.Footnote.cs`, `.Footnote.Media.cs`), and durable body progress, reading-time day accumulation/recovery (`.ReadingTime.cs`), chrome, lifecycle, native (actions, search), native presentation (revision-safe first drawn page) |
| `BookReflectionService.cs` + `BookReflectionFormatting.cs` | book-level reflection persistence, Markdown normalization, preview and citation helpers |
| `BookReflectionPage.axaml.cs` + `BookReflectionCitationSheet.axaml.cs` (Mobile) | mobile reflection editor, Markdown preview and annotation citation picker |
| `MobileShell.*.cs` | shell state, sheets, bars; `MobileShell.AutoSync.cs` coalesces library imports/mutations and reader data writes with a 500ms debounce, preserves changes during an active transfer, cancels account/permit-stale requests and defers power-saving reader work. Native hosts provide automatic progress/background lifetime through `NativeAutomaticSync`; all transfers still share `MobileSync`'s gate and automatic deletion denial. Regression: `SyncBuyoutTests.Automatic.cs`. |
| `Libzora.Infrastructure/LegalDocuments.cs` | Offline legal text loaded from the bundled bilingual articles in `website/`. |
| `AppDataMigrationService.*.cs` | journal, journal I/O, payload, verification, types |
| `InstallationDataCompatibility.cs`, `InstallationOnboardingState.cs` (Infrastructure) | Preserve unselected legacy root libraries and old-brand roots/database names without moving data or WAL; refuse macOS bundle replacement when a configured data root is inside it (including symlinks); installation-wide, version-independent welcome completion with pre-welcome settings compatibility. Explicit account-region selections always win. Regressions: `UpgradeDataCompatibilityTests.cs`, `MobileOnboardingUpgradeTests.cs`. |
| `AppBackupService.*.cs` | export, snapshot/import, files |
| `TtsEnvironmentSetupService.*.cs` | edge-tts, install, python, process, types |
| `TtsCacheManager.cs`, `TtsCacheMetadataStore.cs`, `TtsPlaybackQueue.cs`, `TtsSilenceFileCache.cs`, `SystemTtsNetworkMonitor.cs` | client-side persistent TTS audio cache, SQLite metadata/metrics/checkpoints (`tts-cache.db`), 2 GB pin-aware LRU eviction, request deduplication/retry/backoff, and exact-format trailing silence WAV cache. Fish keys include a language-normalization contract revision so pre-fix audio cannot be reused; other providers retain their keys. |
| `TtsLanguageDetector.cs`, `TtsService.Pauses.cs`, `FishAudioTtsEngine.cs`, `FishAudioModelCatalog.cs` | metadata → voice culture → document-context language fallback, with clear per-segment script overrides. Fish's documented timestamp request sends BCP-47 `language` plus `normalize: true` for number/date normalization, without altering source text or selecting an accent; unknown language is omitted. The model header comes from the user's choice; missing/historical values resolve to the previous explicit `s3-pro-free`, never the provider's recommended default. `FishAudioLanguageTests.cs` and `FishAudioModelSelectionTests.cs` use synthetic text, mock HTTP and isolated caches to cover request headers, migration, per-model cache isolation, cancellation and old-cache behavior. |
| `AiServices.cs` + `AiSettingsStore.cs` / `AiChatClient.cs` / `AiConversationModels.cs` | AI settings, conversation models and chat client |
| `MassStorageKindleDeviceService.*.cs` | detection, books, resources, annotations, device, files |
| `ComposerCore.cs` + `CellFactory*.cs` | layout core and cell factory |
| `ImageCropDetector.cs` + `EpubMangaDetector.cs` | bitmap border auto-crop and EPUB fixed/image manga detection |
| `MicroCss*.cs` | hints, borders, parsing, lengths |
| `VerticalComposer.*.cs` | text, glyphs, debug, cells, images |

## iOS native frontend

- `src/Libzora.Mobile.iOS/NativeUI/*.swift` — SwiftUI screens: bookshelf,
  library, reader (`NativeReader.swift`, `NativeReaderAssistant.swift`,
  `NativeBookReflection.swift`, `NativeBookReflectionPolicy.swift`, `NativeReflectionImages.swift`, `NativeReflectionLiveEditor.swift`,
  `NativeMarkdownParser.swift`, `NativeMarkdown.swift`,
  `NativeBookOpenTransition.swift`, `NativeBookCloseTransition.swift` (window-level captured-reader close flight; transfer the shadow to the live cover before releasing the leaf on display commit),
  `NativeBookOpenTransitionPolicy.swift`, `NativeSwipeDeletePolicy.swift`,
  `NativeLibraryBatchPolicy.swift`, `NativeLibraryBatchSelection.swift`,
  `NativeReaderHighlightPalette.swift`,
  `NativeReaderAdvancedTypography.swift`, `NativeReaderLatinFontPicker.swift`),
  settings, account, membership, theme, widgets.
- `NativeUI/NativeShell.swift` — shared in-app feedback capsule for the shell and reader. The bridge replaces the current message and marks only explicit successes with the desktop checkmark.
- `NativeUI/NativeBridge.swift` — store, bridge requests/events, preferences and library refresh;
  `NativeBridge.Events.swift` — typed events and reader-session state;
  `NativeBridge.Account.swift` — region/account-scoped device-only Apple credential identifiers, foreground/revocation checks and offline local invalidation;
  `NativeAccountSecurityPolicy.swift` — native UTF-16 password/ASCII username validation and revocation policy (`NativeAccountSecurityLogicTests.swift`). Completed security mutations publish canonical account status independently of dismissed SwiftUI reply tasks, preserving the signed-out region/endpoint; passwords also refresh device rows. Expected account/region/endpoint and process-local session generation are checked under the service gate before sending any native security mutation or clearing a revoked credential; delayed callbacks cannot sign out a newly authorized session for the same account. Apple state is checked after local account loading at cold start and foreground entry; successful authorization identifiers are remembered through the managed completion event even if the page task was canceled. `IOSNativeFrontend.AccountSecurityPreview.cs` is a Debug-only, memory-only fixture restricted to `nativepreview` with `--libzora-test-account-security`; `NativeAccountSecurityTests` in `NativeRegistrationTests.swift` exercises submitted sheets' swipe-dismiss protection without real accounts or credentials.
  `NativeStoreKit.swift`, `NativeStoreKitPolicy.swift` and `AccountService.StoreKit.cs` — iOS single-purchase sync, restore, server verification and account/session binding. See [rollout and acceptance](ios-storekit-sync.md); this is not a client-side entitlement grant.
- `NativeCloudStoreKit.swift`, `NativeCloudStoreKitPolicy.swift` and `AccountService.CloudStoreKit.cs` — separate internal Full Beta international cloud subscriptions. Require live internal Beta access, the exact server catalog plus matching annual Apple products in one subscription group, a verified Sandbox app transaction before showing purchase controls (iOS 16+), and a Sandbox receipt scoped to the current Libzora account. Display Apple StoreKit prices. Only the server can confirm a purchase or change cloud rights; the existing cloud status endpoint refreshes usage and entitlements. Production, China and invited Beta cannot use the purchase bridge. The iOS Cloud → Cloud Plus pending badge requires the still-current paid Cloud account snapshot and either verified StoreKit receipts on the same upgraded chain or a short-lived explicit hint from the authenticated Sandbox server. It hides purchase actions without granting or discarding entitlements; the paid plan still follows the server projection. No extra polling or device refresh.
  `NativeBridge.Library.swift` — series front-cover and display ordering helpers;
  `NativeBridge.Reader.swift` — session-identified reader presentations (including same-book reopens), restore, queued opens and teardown;
  `NativeBridge.WidgetReader.swift` — widget reader intents and outgoing-first, latest-intent snapshot handoffs;
  `NativeReaderOpenPolicy.swift` — revision-safe latest-intent queue and active-open deduplication;
  `NativeBridge.Footnotes.swift` — session-scoped footnote event routing and isolated late-footer-refresh regression hooks.
- iOS governs connectivity on genuine requests. `IOSMobileHost` honors older offline choices by pausing automatic work until an explicit sign-in or saving enabled automatic sync; legal onboarding and feature disclosures remain separate. Profile, local reading and backup key controls do not depend on network status.
- `NativeReaderSpeechCache.swift` — iOS chapter selection, current engine/model/voice, exact-cache availability and cancellable chapter job status. The reader owns cache generation and privacy authorization; the sheet polls only while visible.
- `NativeReaderEntryPresentation.swift`, `NativeReaderPresentationPolicy.swift` — first-drawn-frame and viewport acknowledgement gating, stable loading cover and cancellation.
- `NativeReaderFooterTapTarget.swift` — transparent native footer input without merging chapter/position accessibility labels or opening a book illustration.
- `NativeReaderOpenDiagnostics.swift` — opt-in Debug request/first-frame/error-frame/3D-flight timing without book identifiers or content (`--libzora-test-reader-open-metrics`); `tests/Libzora.Mobile.iOS.UITests/analyze-reader-open-timings.py` pairs stages with externally numbered real-book attempts.
- `NativePageSlideTransition.swift`, `NativeDisplayFrame.swift`, `NativeReaderSnapshot.swift` — native display commits and renderer-owned pixel snapshots for GPU-composited reader slides and cover closes; only library and reading-dashboard sessions use 3D book animations.
- `NativeBridge.Navigation.swift`, `NativeWidgetNavigationPolicy.swift` — latest-intent widget link routing, icon-first cold fade over the committed live destination (shelf, tab, or reader); warm widget page slides finish before backend teardown, without resetting live tab/navigation trees.
- `Libzora.Reader/Native{Pdf,}ReaderHost.Presentation.cs` — optional Core presentation-frame capability, notifying only after the current page was drawn.
- `EpubReaderPreparationService.Auxiliary.cs` — marks footnote/endnote-only
  spine documents so they stay resolvable but never count as a page, a chapter
  position, or a page-turn destination.
- `src/Libzora.Mobile.iOS/IOSNativeFrontend.*.cs` — C# side of the bridge,
  split by area (`Library`, `Reader`, `Settings`, `Fonts`, `Preferences`, `ReaderCacheWarmup`).
- `src/Libzora.Mobile.iOS/IOSMobileHost.cs` — host wiring.
- `IOSTtsAudioPlayer.Preloading.cs` owns prepared-audio lifetime; `IOSTtsAudioPlayer.Pause.cs` owns trailing silence PCM playback (`ITtsAudioPausePlayer`); Debug-only `IOSTtsBufferDiagnostics.cs` supplies an offline timing engine for the dedicated simulator fixture.
- `IOSFishAudioSettings.cs`, `NativeUI/NativeSpeechSettings.swift`, `Mobile/MobileSpeechConfiguration.cs` — iOS system/Fish Audio selection, independent voice and model choices (the Fish model uses the same native picker as the system voice and commits immediately), voice preview (`settings.speech.preview`), and write-only device Keychain credentials. Android and the mobile preview route provider/model through the shared `MobileSpeechConfiguration` store. Custom voices are added/renamed by ID through `FishAudioCustomVoiceCatalog`, stored as non-secret metadata and removed only after native confirmation; deleting the selected custom voice resets to a Fish preset, not system speech. Both desktop and iOS use Infrastructure's `FishAudioTtsEngine` (AOT-safe REST JSON); Fish Audio always takes the shared MP3 cache/prefetch path (with word-level timing markers, `AVAudioPlayer` look-ahead preloading, and cross-chapter prefetch), never AVSpeech live playback. System speech caches voices, pre-queues the next `AVSpeechUtterance` with speed-scaled `PostUtteranceDelay`, and falls back to elapsed time when OS word callbacks are absent; the collapsed speech dock renders as a narrow right-edge tab inside a 44pt tap target. Engine/key changes stop and dispose the old reader session before recreation. The form is also reachable from My before playback. `FishAudioMobilePlaybackTests.cs` covers hybrid-player routing/cache/cancellation and model-switch look-ahead clearing; `NativeFishAudioModelTests.swift` is an offline, credential-free model picker/restart regression against the isolated `fishmodelpreview` bundle; `NativeFishAudioTests.swift` is an opt-in real-service iPhone test using an already-provisioned Keychain credential (never test source or logs). Debug-only `--libzora-test-fish-audio` consumes and clears `LIBZORA_TEST_FISH_KEY` from launch process memory into Keychain for local validation; no corresponding Release import path exists.
- `src/Libzora.Mobile.iOS/IOSSecretProtector.cs`, `IOSSecretKeyMigration.cs` —
  device-only Keychain protection and verified migration of legacy sandbox keys.
- `src/Libzora.Mobile.iOS/NativeUI/NativePreferenceEdits.swift` — field-level
  optimistic preference writes, rollback baselines, widget-link and filter policies.
- `NativeUI/NativePrivacySettings.swift` — Profile → Privacy Permissions shows the local AI and speech grants and lets users revoke them independently. Only the corresponding first-use disclosures grant permission; network access is separate.
- `NativeUI/NativeAppleRefundPrivacy.swift`, `AccountService.AppleRefundPrivacy.cs` — Separate, server-authoritative and explicitly opt-in Apple refund information consent. Use the authenticated account/region capability, require confirmation before granting consent, and allow revocation even when new grants are unavailable. Consent only permits a possible submission; delivery requires a matching Apple request and independently verified purchase/supporting records. An enabled refund recommendation is advisory, not a refund decision. Tests: `AppleRefundConsentTests.cs`.
- `NativeUI/NativeFeedback.swift`, `IOSDiagnosticLog.cs` — Profile → Feedback: private, bounded iOS cache of allowlisted failures only; preview, explicitly share the reviewed snapshot via `IOSFileShare`, or clear locally. Covered by `IOSDiagnosticLogTests` and `NativeProfilePageTests`.
- `NativeUI/NativeLegalDocument.swift` — settings navigation to the bundled user agreement and privacy policy.
- `NativeUI/NativeStoragePage.swift` — storage usage chart, per-category breakdown and cache cleanup.
- `NativeAmbientSampling.swift` — visible shelf projection, bounded versioned cover sampling and sRGB artwork palette. `NativeAmbientBackground.swift` owns the wash, launch preparation and settled palette persistence; `NativeAmbientLogicTests.swift` covers sampling and layout with synthetic data.
- `NativeLibraryChrome.swift`, `NativeLibraryScrollChromePolicy.swift`, `NativeShelfCards.swift`, `NativeBookSeriesShelf.swift` — bookshelf scroll chrome, interactive masthead/mask scroll policy, shared cards/navigation, and series panels split from the top-level library page. `NativeSeriesPresentationPolicy.swift` shares the panel/source-badge 260ms expansion/collapse boundary (120ms crossfade without scaling under Reduce Motion). Counts come from the last complete library snapshot, not transient reader/input state; the badge material is drawn outside its disabled input label and cover-only reader flight. `NativeBookPreview.swift` reuses the whole series tile (cover, series title, author and volume badge) with its full source-card frame, keeping cover-only reader-flight hiding separate from atomic preview hiding. Inside the panel, a lifted volume scales around the captured cover center, not the full height of the captioned tile.
- `NativeTheme.swift` — `NativeLiquidGlassSurface.readerToolbar(shape:compact:)` keeps the progress bar’s native regular Liquid Glass and thin-material backing on iOS 26+. Shorter top/search bars, selection actions/palette, speech controls and dock opt into a stronger backing to diffuse page text without covering the native rim. Increase Contrast strengthens the underlay. Reduce Transparency uses an opaque surface; older systems use regular material. Labels and touch targets stay unfiltered. Non-reader glass is unchanged.
- `NativeNavigationBar.swift` — Shared `.nativePageBar(...)` modifier hosting a per-page `UINavigationBar` inside each pushed page's own hierarchy (with a per-`UINavigationController` retained interactive-pop delegate) while keeping the shared `UINavigationController` bar hidden, so back buttons, titles, and trailing actions stay rigidly locked to the sliding page during swipe-back.
- `NativeSyncProviderPicker.swift` — Push selection page for sync providers (`NativeSyncProviderOptionPage`) and per-account-scope non-secret provider/draft persistence (`NativeSyncDraftStore`) split from `NativeSyncSettings.swift`.
- `tests/Libzora.Mobile.iOS.UITests/NativeShelfPreviewTests.swift` — whole-series lift/restore, non-overlapping scrollable menus, reader top/search/bottom glass captures, and idle/playing/searching three-bar comparisons plus long-press selection/palette captures in light/dark (`testReaderThreeGlassBarsInLightAndDark` and the legacy-material variant). Select explicitly with `run-tests.py --suite NativeShelfPreviewTests --only <method>` after grouping two covered public-domain books as “公版阅读选集” and placing that series first in normal grid view in the isolated `nativepreview` library (search intentionally flattens series); never alter the real library for this fixture. The legacy-glass capture forces the fallback in a Debug preview, not an older OS runtime.
- `NativeTrash.swift`, `NativeSwipeDeleteCard.swift`, `NativeDataSafetyPolicy.swift` — independent restore hit targets, acknowledged/confirmed deletion, and portable editing/onboarding policies.
- `NativeLibrary.swift`, `NativeLibraryModels.swift`, `NativeBookActions.swift`, `IOSNativeFrontend.BookFiles.cs`, `MobileBookFileExport.cs` — multi-file details offer a local format picker separate from export. Downloaded readable files come first; after dismissing the sheet, the explicit file ID uses its own reading progress. Ordinary opens still resume the most recent file. Export keeps all original files and their bytes. `NativeLibraryLogicTests` and `NativeDataSafetyUITests.testChooseReadingFormatOpensTheSelectedFile` exercise the picker.
- `IOSFileImportSource.cs`, `IOSImportBatch.cs` — Open In security-scoped background copies, document picker staging, cancellation cleanup and per-file feedback (`IOSImportBatchTests.cs`).
- `NativeBookshelf.swift` sends explicit pull-to-refresh to `IOSNativeFrontend.ShelfSync.cs`; initial load stays local and cloud transfer requires a verified saved connection.
- iOS manual trial: `NativeMembership.swift`, `AccountService.Membership.cs`, `DeviceMembershipService.InvitedBeta.cs`. The server advertises 1–30 days, the claim sends the displayed term as a precondition, and the server supplies immutable expiry dates. Only older production offers fall back to seven days. A fresh account-bound device check and, on Beta, matching Beta access are required for a configurable trial. Registration does not claim it. See `OfficialCloudQaObjectStoreTests.ManualClaim.cs` and `NativeOfficialCloudStorageTests.swift`.
- Invited Beta (server-controlled, off by default): `AccountService.BetaAccess.cs`, `NativeMembership.swift` and `S3SyncService.BetaExport.cs`. Only an explicit internal account can purchase. Public accounts export a standard encrypted backup from a separate temporary library by GET/HEAD until the server deadline, never by opening the normal write-capable sync gate. This is a feature of the Beta build, not a third distribution channel.
- iOS internal Beta: `scripts/build-ios-full-beta.py` defaults to unsigned validation. The explicit local archive path requires an independently verified Beta CloudKit schema, app + widget distribution profiles and Xcode's internal-only export marker. `Info.FullBeta.plist`, `Entitlements.FullBeta.plist` and `LibzoraContainer.h` pin a separate container, not the standard `Info.ICloud.plist` one. `AccountService.FullBeta.cs` probes before sending credentials and validates account and cloud-control replies. No production deployment or upload is performed.
- `NativeBridge.Sync.swift`, `IOSNativeFrontend.Sync.cs`, `IOSNativeFrontend.AutomaticSync.cs`, `IOSNativeFrontend.ShelfSync.cs`, `IOSBackgroundWork.cs` — manual, pull-to-refresh and automatic iOS sync share the gated engine. The app owns pull requests across page navigation and coalesces repeated pulls; active progress and paused/error states follow the account and provider. Successful/no-change outcomes use short-lived toast capsules rather than persistent footers. Loading the sync form shows a neutral checking state until the matching grant is known, never a false disabled toggle. An iOS background lease lets an active transfer continue after switching apps; expiry cancels safely and retry reuses file/upload checkpoints. File counts include existing cloud objects. Regression: `NativeSyncRunTests.swift`, `IOSShelfPullSyncTests.cs`, `SyncBuyoutTests.Automatic.cs`.
- `NativeCloudSyncReset.swift`, `NativeOfflineBackupKey.swift`, `IOSNativeFrontend.CloudReset.cs`, `AccountService.CloudReset.cs`, `S3SyncService.CloudReset.cs`, `OfficialCloudReset.cs` — forgotten-key reset is an explicit owner-authenticated, typed and twice-confirmed action, independent of encryption key and paid sync rights. It requires server-advertised reset support and never falls back to looping over object deletes. The server advances its generation and fences old uploads; accepted generations stay device-local in `S3SyncSettingsStore` and partition cloud baselines/upload spools. Reset preserves local books/reading data, disables sync, clears the local key and library confirmation, and requires new key setup and explicit re-enable. Other devices refuse automatic generation adoption. Physical cleanup can remain pending. Contract/limits: `docs/cloud-sync-reset.md`; regressions: `OfficialCloudQaObjectStoreTests.Reset.cs`.
- Official sync in `IOSMobileHost.cs`, `MobileComposition.cs`, `IOSNativeFrontend.OfficialCloud.cs` and `NativeSyncSettings.swift`: default off. `LibzoraOfficialCloudSandbox=true` requires Debug + the separate `com.kingstacker.libzora.sync25r2isolated` bundle. Production is a separate `LibzoraOfficialCloud=true` build setting. Only a signed-in international session with server-advertised Worker support can see the option. Active device and live storage grant are checked separately from self-hosted rights. The managed switch reuses the local backup key and requests an immediate sync after verified activation. No R2 configuration or credential is accepted from the form. Local disable works without a network grant.
- `NativeSyncSettings.swift`, `IOSNativeFrontend.Sync.cs`, `IOSNativeFrontend.Import.cs` — native sync form and serialized book/TXT imports, including optional rule previews. iCloud local readiness uses `SyncProviderReadiness.cs`, `S3SyncService.ProviderReadiness.cs` and `ICloudSyncProviderFactory.CheckReadinessAsync`; `SyncSettingsPage.ICloud.cs` shares the status/action policy with desktop and native iOS. Probes do not sync or save, run off the UI thread, time out their wait after ten seconds, and share one actual in-flight native call until it completes; system account changes still require explicit settings save. Debug-only `IOSNativeFrontend.ICloudReadinessPreview.cs` and `NativeICloudReadinessTests` in `NativeRegistrationTests.swift` verify that a saved draft does not unlock accountless iCloud. Provider readiness is tested separately in `ICloudReadinessTests.cs` without live iCloud.
- `tests/Libzora.Mobile.iOS.UITests/NativeSyncAccountProfileTests.swift` — isolated Debug preview captures for signed-out login entry, manual same-account resume, and cancellable first-enable library/key confirmation. Select with `run-tests.py --suite NativeSyncAccountProfileTests --only <method>`; `IOSNativeFrontend.ICloudReadinessPreview.cs` supplies memory-only `paused` / `new-account` states, never real credentials or transfers.
- `NativeUI/NativeWelcomeView.swift`, `src/Libzora.Mobile/Views/WelcomeOverlay.axaml` — first-launch mobile welcome guide requiring explicit acceptance of the bundled User Agreement and Privacy Policy.
- `S3SyncService.BetaExport.cs`, `OfficialCloudQaObjectStore*.cs`, `NativeOfficialCloudStorage.swift` — service-reported 7-day trial or 30-day paid retention is read-only. Only explicit exports and missing-book downloads send the scoped retention header to the control plane. Use an isolated scratch library for encrypted backup; the client never deletes expired data, infers deletion from the clock, or issues a write from this path. Cloud backup exports estimate download size from object metadata / snapshot file sizes and stream monotonic byte progress through download and `.libzora` packaging (`AppBackupProgress` → iOS `dataBusy` progress bar).
- `IOSNativeFrontend.MemberPerks.cs`, `IOSLocalEntitlement.cs`, `IOSLocalGrantStore.cs` — device-verified local-only perks in a separate non-synchronizing, this-device-only Keychain record. Trial and device-verified paid Cloud feature grants use the earlier of the actual expiry, session expiry, and the 24h/7d offline window, with elapsed-time checks. Manual cloud capacity and subscription labels are never functional grants; old cloud-only local records require a fresh device check. A confirmed lifetime purchase always remains a one-time purchase, but iOS grants local extras offline for up to 30 days from the latest verified server device check. A naturally expired session can preserve that existing deadline only if the local device proof matches the exact expiring account and session; no token or sync access survives. Offline observations can raise an anti-rollback floor but cannot renew the grant. Legacy lifetime records without a signed-in device time anchor require a fresh online check. Sign-out, account/region changes and observed revocation end the local grant. No local credential can authorize sync. Speech settings/runtime use the effective native voice and stop privileged preview, cached playback and chapter jobs on downgrade. The App Group gets only the existing deadline; widgets fall back to the tree without erasing the saved companion. Trial claim and StoreKit follow separate account-scoped server actions.
- `IOSNativeFrontend.OfficialCloud.cs`, `NativeUI/NativeOfficialCloudStorage.swift`, `NativeOfficialCloudStorageSection.swift` — signed-in international account space comes only from the versioned official-cloud status endpoint. Scoped memory-only snapshots expire; space never combines with iCloud, S3 or WebDAV. The Swift bridge shows quota less committed and pending usage, without returning account or device IDs.
- `NativeUI/NativeMembershipCards.swift` — iOS account catalog uses a full-width Lifetime reading pass and responsive compact Free/Trial cards. The compact group shares one column count and a text-measured height across roles, including the upgrade-pending badge and accessibility size. The current badge wraps intact; cards keep their navigation identifiers and never grant entitlements.
- `NativeUI/NativeAccount.swift` / `NativeMembership.swift` / `NativeCloudStoreKit.swift` — logout, device sign-out and cloud backup export use centered native alerts with explicit confirmation/cancel. The unified "官方云额度" section immediately before account deletion shows a graphical used/remaining bar while active, and shows used storage plus paused-sync notice, export deadline and the single backup export action once expired. Cloud plan details distinguish in-flight beta/StoreKit loading (`NativeCloudCatalogPresentation`) from unavailable status and cache valid catalog offers per scope for 120s. Source composition checks: `tests/ScriptTests/test_ios_account_actions.py`; logic coverage: `NativeCloudStoreKitLogicTests.swift`, `NativeOfficialCloudStorageTests.swift`; alert cancellation/reopening UI regression: `NativeAccountSecurityTests.testLogoutShowsCenteredAlertAndCancelKeepsSession`.
- `NativeUI/NativeAccountPlanDetails.swift` — Free, 7-day Trial and Lifetime iOS membership catalog details. Trial and Lifetime share the same benefits list; plan browsing does not change account or sync authorization. Desktop-only catalog items are labeled separately. Existing server and StoreKit checks remain authoritative.
- `NativeUI/NativeAppleSignIn.swift`, `NativeUI/NativeAccountSecurity.swift` — native Sign in with Apple coordinator (SHA-256 nonce), custom sign-in/sign-up button with the shared account font and original licensed Apple logo artwork (`NativeAccountAuth.swift`), and native Apple ID linking in `NativeAccount.swift`, plus passwordless-aware profile edit, initial/change password, and account closure sheets. iOS entitlements default `EnableAppleSignIn=false` (`Entitlements*.AppleSignIn.plist` opt-in when enabled); `EnableAccountUi` defaults to `true` in both Debug and Release (`LIBZORA_ENABLE_ACCOUNT_UI`), and `IOSNativeFrontend.Attach` publishes per-region `accountAvailability` from `AccountAvailability.IsAccountAvailable` so International is open and China stays gated with an unavailable modal notice.
- `src/Libzora.Mobile.iOS/PrivacyInfo.xcprivacy`, `src/Libzora.Widgets/PrivacyInfo.xcprivacy` — Required Reason API privacy manifests bundled into the main iOS app and WidgetKit extension.
- `src/Libzora.Mobile.iOS/build-pdfium-framework.sh`, `src/Libzora.Mobile.iOS/fix-ios-framework-plists.py` — wraps `libpdfium.dylib` into `Frameworks/libpdfium.framework` with `minos` matching `SupportedOSPlatformVersion`, resolves it in `Main.cs`, and normalizes embedded device framework `Info.plist` manifests before codesign.
- `scripts/build-ios-testflight.sh`, `scripts/prepare-ios-testflight-signing.py`, `scripts/verify-ios-ipa.py`, `docs/ios-testflight.md` — TestFlight `.ipa` build, distribution profile validation, Production iCloud entitlement and widget manifest checks, and release guide (`tests/ScriptTests/test_ios_testflight_packaging.py`). `Libzora.Widgets/build-ios-widgets.sh` generates iOS device SDK metadata and matching widget symbols for the Xcode archive.
- `NativeUI/NativeReadingData.swift` — reading-material book headers only expand/collapse their children (including removed books); only child entries open their saved reading location or reflection editor. `NativeRecentReadingBooks.swift` keeps stable book-card identities for animated recent-reading promotion and leading-slot scrolling; dashboard refresh waits for reader close/save completion so it does not reorder beneath the closing cover.
- `tests/Libzora.Mobile.iOS.UITests/NativeReadingStatsTests.swift` / `prepare-reading-stats-preview.py` — independent covered-book reading/listening palette captures, entry status-bar timing, material-header folding/child navigation, and repeated recent-book promotion after reading (including a horizontally scrolled strip). The statistics fixture seeds only the default International-region directory (no copying between regions); pass `--covers-from` when public-domain covers are outside the checkout.
- `ReadingStatsReimportTests.cs` (core), `NativeReadingStatsReimportTests` in `NativeReadingStatsTests.swift`, `prepare-reading-stats-reimport-preview.py` / `ReadingStatsReimportHarness/` — real import → time → delete → reimport regression, isolated before/after captures, and SQLite backup snapshots. Ordinary deletion retains time; the shared service resolves only valid, equal SHA-256 identities to current book/file IDs and sums original components for both dashboard and per-file stats. Absolute saves subtract inherited components to avoid counting history twice. No stats/session/counter rows are moved or deleted, no new schema is required, and daily data/sync components remain unchanged; rolling back the app restores the previous display without needing to restore a database. Existing `ReaderReadingHistory` initialization backfills legacy trash fingerprints; absent or invalid fingerprints remain separate rather than guessing from title/author. Select the two XCTest methods explicitly; use a pre-fix app for `testBeforeFixShowsTwoIncarnations`, then update the same dedicated bundle with `--preserve-data` for `testReimportCombinesHistoryAndCurrentBookStillOpens`.
- `tests/Libzora.Mobile.Tests/MobileUiDispatcher.cs`, `MobileUiDispatcherTests.cs` — await asynchronous Avalonia headless callbacks through teardown, propagating cancellation and exceptions to xUnit.
- `tests/Libzora.Mobile.Tests/ReaderPageTransitionTests.ContinuousRegression.cs`, `tests/Libzora.Tests/ReaderContinuousProgressTests.cs`, `NativeReaderChapterContentCacheTests.cs` — scroll/seek percentage round trips, exact signed carry, reversal, committed-only saving, note-cache isolation, completion task ownership and cache bounds.
- `tests/Libzora.Mobile.iOS.UITests/ActualBookImportHarness/`, `prepare-actual-books-preview.py`, `ActualBookOpenTests` — isolated, real import/cover pipeline for all supplied EPUB/PDF/TXT/MOBI files, including safely repackaged expanded EPUBs; external source manifest and numbered two-pass open/scroll/restore captures.
- `tests/Libzora.Mobile.iOS.UITests/` and `.LogicTests/` — behaviour contracts; `WidgetHomeScreenTests` verifies real medium-widget book switches and, with `prepare-reader-scroll-preview.py`, finger-distance scrolling and bidirectional short-chapter handoffs; held-touch checkpoints plus `check-reader-held-drag.py` measure actual pixel displacement and release drift, with equal-distance velocity and multi-book open checks in the same suite; `NativeDataSafetyUITests` / `prepare-ios-safety-preview.py` use an independent covered-book/PDF/TXT fixture bundle for deletion, onboarding, editing and file-action regressions.

## Where to look for common tasks

| Task | Start here |
| --- | --- |
| Reader UI or page-turn behaviour | `MainWindow.ReaderPaging.cs`, `MainWindow.ReaderInteraction.cs` |
| EPUB parsing or pagination | `src/Libzora.Layout/IO/`, `src/Libzora.Layout/Layout/` |
| Manga mode (EPUB detection, crop, Webtoon) | `EpubMangaDetector.cs`, `ImageCropDetector.cs`, `src/Libzora.Reader/NativeReaderHost*.cs`, `src/Libzora.Mobile.iOS/NativeUI/NativeReader.swift` |
| PDF viewing, zoom, auto-crop | `src/Libzora.Reader/NativePdfReaderHost*.cs`, `PdfReaderLayout.cs` |
| Book library list, grid, selection | `MainWindow.Library*.cs` |
| Series stacking and volume promotion | `src/Libzora.Core/BookSeriesGrouping.cs`, `src/Libzora.App/SeriesShelfProjection.cs`, `MainWindow.LibrarySeries.cs` |
| Book import pipeline | `MainWindow.LibraryImport.cs`, `src/Libzora.Application/` |
| Kindle device transfer | `MainWindow.Stage3Device*.cs`, `src/Libzora.Infrastructure/` |
| Apple CloudKit V2 transport | `Libzora.Platform.Common/AppleCloudKitSync*.cs`, `AppleICloudSyncFileSystem.CloudKit.cs`, `Apple/LibzoraCloudKit.m`, `Apple/LibzoraCloudKitManifest.h`: private custom atomic zone (`lz-sync-v2-`), same-zone atomic `ctrl-v2` manifest, exact metadata reads and post-verified atomic batch deletion. |
| S3 / WebDAV / iCloud sync | `S3SyncService*.cs`, `S3SyncService.Trash.cs`, `S3SyncService.ICloudLocalCopy.cs`, `MainWindow.Stage3SettingsS3*.cs`, `docs/icloud-sync.md` |
| Backup and encryption | `MainWindow.Stage3Backup.cs`, `src/Libzora.Infrastructure/` |
| SQLite schema or queries | `src/Libzora.Infrastructure/SqliteBookLibraryService*.cs` |
| iOS screen | `src/Libzora.Mobile.iOS/NativeUI/`, `IOSNativeFrontend.*.cs` |
| Widgets | `src/Libzora.Widgets/Shared/WidgetViews.swift` (continue/stats/empty states), `WidgetTheme.swift` (shared heading/fonts/metrics), `WidgetContinueBooksLayout.swift` (adaptive book slots), `WidgetReadingTreeView.swift` (tree widget layout), `WidgetCompanionCard.swift` (iOS small/medium scenes), `WidgetCompanion.swift` / `Libzora.Widgets/CompanionAssets` (front-facing 512px cat, dog and fox art; paw-anchored growth; native seasonal and holiday details), `CompanionBotanicalArtwork.swift` (seven structural stages each for plum, orchid, bamboo and chrysanthemum; soil conceals roots), `WidgetModels.swift` (App Group choice, portrait geometry, shared picker/widget vocabulary and snapshots), `NativeCompanionSettings.swift` (iOS Widgets → Reading Companion picker; shared real-growth preview from the local widget snapshot; eight picker icons; reload only LibzoraTree; original Canvas tree remains Free, the other seven require active member perks; retired IDs fall back to tree without rewriting progress), `WidgetReadingTreeModel.swift` (growth/activity profile), `WidgetReadingTreeGeometry.swift` (deterministic skeleton/viewport, root-anchored 82% tree scale, independent sky band and bounded single-tier fringe; never deform the crown around the sun or cascade outer twigs toward the ground), `WidgetReadingTreeBotanicalGeometry.swift` (scale-locked accent metrics and translation-invariant petals), `WidgetReadingTreeSolarTerms.swift` (Foundation-only astronomical term calendar and local civil-day boundaries), `WidgetReadingTreePhenology.swift` (24 distinct, growth-independent foliage/bud/frost/snow profiles), `WidgetReadingTreeCanvas.swift` / `WidgetReadingTreePrimitives.swift` / `WidgetReadingTreePalette.swift` / `WidgetReadingTreeDecorations.swift` / `WidgetReadingTreeSolarTermDecorations.swift` (branch-anchored buds/bloom clusters/dew and frost), `WidgetReadingTreeSolarTermScene.swift` / `WidgetReadingTreeSolarTermMotifs.swift` (bounded atmospheric support, no detached oversized leaf/flower/twig badges; progressive autumn gold) / `WidgetReadingTreeFestivalLayout.swift` (pure hero-motif identities and scale-locked bounds), `WidgetReadingTreeFestivalDetails.swift` / `WidgetReadingTreeFestivalMotifs.swift` (canonical holiday compositions and vector primitives shared by all growth stages; overlapping holidays retain both motifs), `NativeWidgets.swift` |
| App icons | `scripts/generate_app_icons.py` (flat exports for Windows, Linux, Android, Website, legacy fallback, and tray glyphs; `--sync-macos-dock` re-renders `Assets/Icons/libzora-dock.png` from macOS Icon Composer), `scripts/test_generate_app_icons.py`; both macOS (`scripts/macos/Libzora.icon/`) and iOS (`scripts/ios/Libzora.icon/`) use matching minimalist black-and-white Icon Composer documents (two page groups, four sharp SVG layers `01-Back-Glass.svg`..`04-Front-Ink.svg`; effects are rendered by Icon Composer/ACTool), with resource/appearance regressions in `scripts/test_ios_layered_icon.py`. The flat generator does not overwrite either Apple layered document; Windows/Linux/Android/Website keep the flat minimalist design. Windows window/taskbar uses `Assets/Icons/Libzora.ico` via `MainWindow.LibraryChrome.cs`, and its notification area uses pure black `tray-windows.ico` / white `tray-windows-white.ico` via `MainWindow.Tray.cs`. `Core/ISystemTrayTheme.cs` and `Platform.Windows/WindowsSystemTrayTheme.cs` watch the shell's `SystemUsesLightTheme` independently of the app theme; registry notification regressions: `tests/Libzora.Tests.Windows/WindowsSystemTrayThemeTests.cs`. macOS menu bar keeps its existing template glyph (`tray.png`). |
| macOS distribution signing | Release and Development Build use `scripts/macos/ci-signing.py` for temporary Actions Secrets setup and cleanup. `scripts/build-macos-release.sh`, `scripts/merge-mcp-payload.py` (shared with `scripts/build-linux-release.sh`) and `scripts/macos/distribution.sh` deduplicate the bundled MCP server payload and sign, notarize, staple and verify each DMG, recording public submission results separately from credentials. `scripts/sign-macos-build.sh` supports local signing and parallel notarization of existing Actions builds. `scripts/macos/actions-build.py` validates run provenance, artifact digests and bundle layout. See `docs/macos-notarization.md`, `tests/ScriptTests/test_macos_dmg_installer.py` and `scripts/test-release-workflow.mjs`. |
| Plugin API | `docs/plugins.md`, `src/Libzora.Core/` plugin contracts |
| MCP 接入、权限与桌面托管 | `docs/mcp.md`, `src/Libzora.McpServer/`, `MainWindow.McpRuntime.cs` |

## Build and test

- Widget reading-tree regressions: `tests/Libzora.Mobile.iOS.LogicTests/WidgetReadingTreeLogicTests.swift` covers growth, scale-locked botanical geometry, crown/sky separation, seasonal retention, recognizable festival hero silhouettes/bounds and simultaneous holidays; `WidgetSolarTermLogicTests.swift` covers all 24 astronomical term dates, local civil-day/time-zone boundaries, leap years and rollover. Both are registered in `run-tests.sh`; native Swift/WidgetKit builds still require macOS/Xcode.
- Kindle USB sync regressions: `tests/Libzora.App.Tests/KindleAnnotationProgressTests.cs`, `KindleBookmarkFullSyncTests.cs`, `KindleFullSyncCompletionTests.cs`, `KindleLibraryLayoutTests.cs`, and `tests/Libzora.Tests/KindleAnnotationTextCacheTests.cs` cover task ownership, modal safety, partial outcomes, post-import skipped annotations and exact-edition text reuse.
- `tests/Libzora.App.Tests/KindleSettingsExitTests.cs` verifies that changing Kindle delivery settings does not create an unrelated cloud-sync draft or block quitting when no sync key is configured.

```bash
# Desktop (macOS example)
dotnet build src/Libzora.Desktop.MacOS/Libzora.Desktop.MacOS.csproj

# Fast UI-layer check while iterating
dotnet build src/Libzora.App/Libzora.App.csproj

# Core suites
dotnet test tests/Libzora.Tests/Libzora.Tests.csproj
dotnet test tests/Libzora.App.Tests/Libzora.App.Tests.csproj
```

- MCP 服务端测试：先构建 `src/Libzora.McpServer`，再把产物 DLL 路径设为 `LIBZORA_MCP_TEST_SERVER`。
  `python -m unittest discover -s tests/Libzora.McpServer.Tests -p test_mcp_protocol.py -v` 覆盖 stdio/HTTP 协议、鉴权与动态权限；
  `python tests/Libzora.McpServer.Tests/test_mcp_queries.py` 和 `test_content_tools.py` 覆盖查询、设备选源、正文与回收站分页。
- iOS is built with `scripts/` helpers or Xcode; see
  [ios-development.md](ios-development.md), [ios-testflight.md](ios-testflight.md), and [ios-native-frontend.md](ios-native-frontend.md).
- General AI/maintainer rules are in `AGENTS.md`.

## Code organisation rules

1. Keep a source file under ~800 lines. When a `MainWindow` partial or service
   grows past that, split it along an existing feature boundary rather than
   adding a new `#region`.
2. Name new partials `MainWindow.<Area><Aspect>.cs` so the file list stays
   sortable by feature.
3. Put business orchestration in `Libzora.Application`, not in the window.
   The window should translate UI intent into service calls.
4. Put platform-specific behaviour behind a `Libzora.Core` interface and
   implement it in `Libzora.Platform.*`.
5. Every behavioural change needs a test in `tests/`; UI-layer changes should
   also be run in the simulator or desktop app.

## 关键约束

- 阅读进度使用 `ReaderContentPosition` 保存正文偏移、图片序号、备用页索引和页内位置；不得只依赖 `ScrollPosition` 数值跨模式恢复。
- 耗时操作继续使用后台任务中心展示进度和完成记录，避免在主窗口重新分散临时进度面板。
- EPUB 落盘必须继续净化 `script`、`iframe`、`on*`、`javascript:` 和外部资源；不要启用书籍脚本或扩大导航白名单。
- Kreader 切章和导航沿用取消令牌、会话序号和 gate；禁止从宿主回调直接并发切章。加载中、已取消和旧请求不得回写当前阅读位置。
- 正文偏移必须遵循 `XhtmlChapterLoader` 的 `textContent` 约定，否则旧批注、搜索、书签和进度会错位。
- 竖排分页是固定字格布局；`VerticalWriting` 与双页、滚动模式的组合规则不能随意放宽。数字、拉丁字符、禁则和标点规则集中在 `src/Libzora.Layout`。
- SQLite 新表和索引使用 `IF NOT EXISTS`；旧表加列前检查 `PRAGMA table_info`。新增同步实体必须在 `S3SyncService.EntityRegistry.cs` 注册，并补齐增量、合并、删除、清理和对象引用测试。
- 同步协议新增可选字段时保持当前版本 6，并保留未知字段及原始时间戳；字段改名、删除、类型变化或语义变化必须提高最低读取协议。存在未知数据时不得自动淘汰远端快照或清理对象。
- Windows WebView2 指针由 Avalonia 管理，不得手动释放或反射操作 COM 类型。
- AXAML 初始化期间可能触发 UI 事件，保留空值和就绪状态守卫。
- UI 保持现有黑白灰、直角细线和低干扰视觉风格。新增可操作控件应补充 `AutomationProperties.Name`。
- 随包插件：`plugins/book-translation` 由 `src/Libzora.App/Libzora.App.csproj` 复制到输出目录的 `bundled-plugins/`，桌面端启动时由 `PluginManager.InstallBundled` 装进数据根目录的 `plugins/`。不要直接放进程序目录的 `plugins/`，因为 macOS/Linux 的数据根目录不在程序目录。修改插件源码后必须递增它的 `manifest.json` 版本号，否则已安装的用户收不到更新。用户卸载过的随包插件不会被自动装回，这个行为依赖 `bundled-plugins.json`，不要删掉。新增随包插件时，在 csproj 中照同样方式加一组 `Content`。UI 测试窗口（`SettingsTests.TestWindow.Create`）把 `_bundledPluginsDirectory` 设为 null，否则随包插件会被自动装进测试数据目录，干扰插件相关断言。
- 插件接口（`apiVersion` 1）只做增量：新增方法要同时加进 `PluginBridge.Methods`（`libzora.capabilities.methods` / `libzora.has()` 依赖它）、`PluginPageComposer` 的桥接模板、`sdk/libzora.d.ts` 和 `sdk/libzora-mock.js`，并更新 `docs/plugins.md`。不要删改已有方法的参数和返回字段；不兼容改动只能放到 apiVersion 2。新增权限要在 `MainWindow.Plugins.cs` 的权限说明、`libzora-plugin validate` 的输出和 `BuildCapabilities` 中同步。
- 插件签名：官方私钥在维护者机器的 `~/.config/libzora/plugin-signing/official-p256.pem`（密钥 ID `f0ea42f21080a2fb`），公钥写在 `PluginSignature.OfficialKeys`。私钥绝不能进仓库；丢失后只能换新钥并发版更新 `OfficialKeys`，已装用户升级时会看到“签名者变了”的警告。CI 若要发布插件，把私钥存为 secret，写到临时文件后用环境变量 `LIBZORA_PLUGIN_SIGNING_KEY` 指向它。
- 插件安装和升级只通过本地 `.libzoraplugin` 导入，开发模式支持从文件夹安装；不提供在线插件目录和插件在线更新检查。`scripts/publish-plugins.sh` 仍用官方私钥把 `plugins/` 打包签名到 `website/plugins/`，用于手动下载后本地导入，不生成在线索引。保留插件运行时、权限和签名校验、随包插件及其升级行为。
- 插件脚本（词典/翻译/后台）在 `PluginScriptRuntime` 的 Jint 沙箱里运行，每次调用新建引擎，经同一个 `PluginBridge` 做权限检查；不要给它开放 CLR 访问或任何需要弹窗的宿主接口。后台调度在 `PluginBackgroundScheduler`，状态文件 `plugin-data/background-state.json`。
- `Strings.zh-CN.axaml` / `Strings.en-US.axaml` 不能有重复键（曾在 820df2e 引入过 `Ui.Auto.39932F24FE11A6BA` 重复，已删除）；新增文案前先搜索键是否已存在。
- 内置字体兼容层依赖 Avalonia 12.1.1 私有字体 API。升级 Avalonia 或更换内置字体时必须重跑字体生命周期、样式组合和完整 UI 回归。

## 跨平台验证与交付

当前开发阶段暂不处理 Android 专属改动、构建、测试、安装或截图；共享接口仍保持兼容。待维护者要求恢复 Android 工作后，再按下述通用矩阵验证。多语言开发阶段仅维护简体中文、英文和繁体中文，其他语言等版本稳定后补译；已有译文保留。

先根据改动、依赖关系和用户指定目标确定受影响的平台；开发机器的系统不等同于产品目标。默认在当前开发平台构建与任务相关的项目并运行适当测试；用户明确指定其他目标时，按指定目标验证。不默认构建所有平台，也不因在 Windows 开发 iOS 专属代码就交付 Windows 桌面包。无法验证指定目标时，先完成能运行的检查，说明缺少的环境与剩余验证，不把其他平台的结果当成该目标通过。纯文档修改无需构建应用，除非用户明确要求。

| 改动范围 | 应检查的影响及优先验证 |
| --- | --- |
| `Core`、`Application`、`Infrastructure`、`Layout`、`Reader` | 检查桌面和移动端调用方；按改动运行 `tests/Libzora.Tests`、`tests/Libzora.App.Tests`、`tests/Libzora.Platform.Common.Tests` 和相关移动端测试。需要关注平台实现、字体、原生库或路径时，列出受影响但未验证的平台。 |
| `App` 或桌面 head / `Platform.*` | 检查相关桌面平台；运行相关核心或 UI 测试。Windows WPD 等修改还应在 Windows 运行 `tests/Libzora.Tests.Windows`；macOS MTP、Linux 平台能力需在对应环境验证。 |
| `Mobile` 共享代码 | 考虑 Android、iOS 及桌面预览；运行相关 `tests/Libzora.Mobile.Tests` 和 `tests/Libzora.Mobile.Coordinator.Tests`，以及受影响的核心测试。共享测试通过不代表移动端应用或设备验证通过。 |
| Android / iOS 专属代码、原生桥接或资源 | 构建并测试相关目标；检查共享层和另一端是否受到接口或数据格式变化影响。用对应模拟器或真机验证受影响行为，环境不可用时记录未覆盖项。 |
| 同步、备份、持久化或格式兼容 | 检查各客户端、旧数据和升级路径；除相关自动测试外，按改动评估跨平台互操作及真实服务或设备验证。 |

示例测试入口（按改动选择；默认排除 `Slow`，需要慢测试时增加 `-p:RunSlowTests=true`）：

```bash
dotnet test tests/Libzora.Tests/Libzora.Tests.csproj
dotnet test tests/Libzora.App.Tests/Libzora.App.Tests.csproj
dotnet test tests/Libzora.Platform.Common.Tests/Libzora.Platform.Common.Tests.csproj
dotnet test tests/Libzora.Mobile.Tests/Libzora.Mobile.Tests.csproj
dotnet test tests/Libzora.Mobile.Coordinator.Tests/Libzora.Mobile.Coordinator.Tests.csproj
# Windows only, for relevant WPD / platform changes
dotnet test tests/Libzora.Tests.Windows/Libzora.Tests.Windows.csproj
```

桌面项目的构建入口见 [AGENTS.md](../AGENTS.md#5-build-test--known-gotchas)。移动端与桌面分属不同解决方案，`Libzora.sln` 的结果不能代表移动端通过。Android 项目 `src/Libzora.Mobile.Android/Libzora.Mobile.Android.csproj` 需要相应 .NET Android workload 和 Android SDK；按目标设备选择模拟器或真机及架构。iOS 项目 `src/Libzora.Mobile.iOS/Libzora.Mobile.iOS.csproj` 的构建和 Swift 逻辑测试需要 macOS、Xcode 和相应 .NET iOS workload；模拟器与真机的 RID、签名和安装要求不同，见 [iOS 开发指南](ios-development.md) 与 [iOS 原生前端](ios-native-frontend.md)。`dotnet workload list` 可查看已安装 workload；具体版本和设备状态需在验证时核对。

提交结果时分别报告实际运行的**构建、自动测试、应用启动或模拟器、真机 / 外设**，包括平台、架构、命令与结果；注明未执行的项目和原因。编译或共享测试通过不等于应用启动、UI 交互、真实设备或跨平台互操作已验证。

### 更新下载与镜像

更新检查、校验文件和安装包使用同一套代理设置；软件代理为空时遵循系统代理，填写 HTTP/HTTPS 代理时使用该地址。更新清单中安装包和 `SHA256SUMS.txt` 各自可选添加 `mirror_urls` HTTPS 地址数组，例如 `"mirror_urls": ["https://<cn-host>/path/package", "https://<global-host>/path/package"]`。这些地址必须由服务端实际部署、与主地址提供同一版本及同一内容，清单中的主地址仍为 `browser_download_url`。客户端探测安装包主地址和最多四个镜像，通过当前网络/代理选择响应最快的可用地址，失败时尝试其他已探测地址；校验文件按地址顺序回退。这反映实际网络路径，不依赖账号区域或 IP 地理定位。没有配置其他镜像时继续使用现有主地址。

服务器正确支持 HTTP Range 时，大包按四段并发并保留按 SHA-256 和长度区分的未完成片段，重试可续传；服务器不支持或不再遵守 Range 时回退完整下载。只有完整文件通过 `SHA256SUMS.txt` 校验后才可交给安装器。新增镜像并不会自动部署国内或国外服务器，也不会改变账号数据的区域隔离规则。

当前 [PR 自动验证](../.github/workflows/cross-platform.yml) 在 Linux x64 执行便携测试、UI 冒烟和 Linux 打包检查；它不会自动证明 Windows、macOS、Android 或 iOS 通过。[开发构建](../.github/workflows/dev-build.yml) 是手动触发的多平台流程，并可能产生发布产物，不能当作每个 PR 已自动执行，也不要仅为验证而擅自触发发布。检查实际 CI 结果并记录覆盖范围。

### Windows 桌面 Debug 交付

当 Windows 桌面应用属于本次目标时，按既有约定生成自包含 Windows x64 Debug 版；仅 Windows 是开发主机并不自动使其成为交付目标：

```powershell
dotnet publish src\Libzora.Desktop.Windows\Libzora.Desktop.Windows.csproj -c Debug -p:Platform=x64 -r win-x64 --self-contained true -p:PublishSingleFile=false
robocopy src\Libzora.Desktop.Windows\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\publish artifacts\Libzora-debug-win-x64-latest /E /XF libzora-crash.log /XD data backups
```

`robocopy` 退出码不大于 7 表示成功。同步只覆盖文件，不能删除 `data/`、`backups/` 或其他用户运行数据；交付前确认 `Libzora.exe`、`hostfxr.dll`、`hostpolicy.dll`、`coreclr.dll` 存在，必要且环境允许时从 `artifacts/Libzora-debug-win-x64-latest/Libzora.exe` 启动冒烟测试。覆盖同步可能留下旧程序文件；需要验证干净产物时，使用未使用过的独立目录作为 `dotnet publish -o` 输出并在该目录检查，明确说明固定交付目录可能有残留，勿删除现有目录或数据。除非用户明确要求，不生成 Release EXE、安装包或便携包。

### 历史验证记录

2026-10-22、提交 `db7837f` 的交接曾记录 `System.Security.Cryptography.Pkcs 10.0.0` 的依赖审计失败；当前项目已显式引用更新版本，是否通过仍须以当前审计为准。2026-10-17 的快速回归结果也不能作为后续提交的测试结论。旧交接的完整内容可通过 Git 历史查看。

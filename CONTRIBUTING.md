<!--
  CONTRIBUTING.md. Contributor guidelines for the Jellyfin Helper plugin.
  This file uses UTF-8 encoding and may contain emoji characters.
  If your editor shows garbled characters, ensure UTF-8 is set.
-->

# Contributing to Jellyfin Helper

Thank you for your interest in contributing! This guide covers everything you need to get started.

## Table of Contents

- [Development Setup](#development-setup)
- [Building the Plugin](#building-the-plugin)
- [Testing](#testing)
- [Architecture Overview](#architecture-overview)
- [Configuration Page Build System](#configuration-page-build-system)
- [Adding a New Feature](#adding-a-new-feature)

## Development Setup

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [Jellyfin Server 12.4.x](https://jellyfin.org/docs/general/administration/installing) (for runtime testing)
- Recommended: [JetBrains Rider](https://www.jetbrains.com/rider/) or [Visual Studio 2022+](https://visualstudio.microsoft.com/)
- Recommended: [Node.js 26+](https://nodejs.org/) (for JavaScript linting; E2E Playwright requires 26+)

### Clone and Build

```bash
git clone https://github.com/JellyPlugins/jellyfin-helper.git
cd jellyfin-helper
dotnet build
```

### Install for Testing

After building, copy the output DLL to your Jellyfin plugin directory:

```bash
# Linux/macOS (local user install)
cp Jellyfin.Plugin.JellyfinHelper/bin/Debug/net10.0/Jellyfin.Plugin.JellyfinHelper.dll \
   ~/.local/share/jellyfin/plugins/JellyfinHelper/

# Linux (system service / package install - path may vary by distro)
# sudo cp Jellyfin.Plugin.JellyfinHelper/bin/Debug/net10.0/Jellyfin.Plugin.JellyfinHelper.dll \
#    /var/lib/jellyfin/plugins/JellyfinHelper/

# Windows
copy Jellyfin.Plugin.JellyfinHelper\bin\Debug\net10.0\Jellyfin.Plugin.JellyfinHelper.dll ^
     %LOCALAPPDATA%\jellyfin\plugins\JellyfinHelper\
```

Restart Jellyfin after copying.

## Building the Plugin

```bash
# Debug build
dotnet build

# Release build (used for distribution)
dotnet build -c Release

# Build and run tests
dotnet test
```

### Build Output

The build produces:

- `Jellyfin.Plugin.JellyfinHelper.dll` (plugin assembly with embedded resources)
- `configPage.html` (generated configuration page, embedded in the DLL at build time)


See [Configuration Page Build System](#configuration-page-build-system) for how the config page is composed.

## Testing

### Multilingual Genre Metadata

Genre names and spelling variants live in `Jellyfin.Plugin.JellyfinHelper/i18n/<language>.json` tables:

```json
"genre.12": "Adventure",
"genre.878": "Science Fiction|Sci-Fi|SciFi|Science-Fiction"
```

Use one `genre.<TMDb-ID>` key per genre. Separate alternative metadata spellings with `|`; no additional alias key is needed.
The normalizer loads every embedded language file automatically; adding a language needs no normalizer language list.
Keep translation keys consistent with `en.json`. Unknown custom genres remain available, and compound TV genres share movie semantics without changing the original display metadata.

Recommendation tests cover raw, localized and canonical inputs at both training and inference boundaries.
All trainable models use v6 with 41 shared features. Unsupported parameter schemas require new fitting; they are never rewritten on load. Real API histories and credentials must never be committed as test fixtures.
GitHub Pages uses the shipped admin UI with synthetic `docs/mock/mock-data.js` responses; keep model metadata, effective shares and evidence labels aligned with the API. The demo regression is listed in `test/ui/README.md`.

- Sort the final filtered, diverse own pool by score; preserve Trakt source order and playlist engine order.
- Recheck Trakt against the current user's own pool before delivery/capping and browser-cache rendering; match TMDb ID/media type, never score.
- Restricted profiles require verified current-country certifications; fail closed (30-second budget).
- Optional enrichment: at most 20 details / 15 seconds per user, three parallel reads; own-source title/type/genre lanes share the frontier. Selected-title status checks: separate eight-second deadline.
- Recheck requests and coordinate TMDb ID/media type; Seerr decides TV seasons. Enrichment never gates Request.
- Only confirmed duplicate intent earns feedback from the current user's original snapshot; errors and ownership do not.
- After successful card removal, fetch fresh delivery-bound reserve cards; never automatically repeat an action.
- Discovery tab changes must isolate in-flight responses and impression callbacks by source and delivery. Cached cards must not acquire another response's delivery receipt; stale callbacks must not clear the active list or submit impressions for it.
- Keep unknown/empty metadata distinct, episode/parent provenance separate, and prediction snapshots immutable.
- Audio/subtitle affinity needs availability and personal playback evidence; saved indexes are not earlier playback events. Historical rows are dated and self-excluded; fitting-only imputation leaves stored snapshots untouched.
- Franchise IDs need no BoxSets; progression requires real, self-excluded membership.
- Collection continuation requires every known member to remain resolvable in the scoped population; missing/excluded members keep only that sequence neutral. Genre/alias tags are not narrative evidence.
- Inactive-model retirement keeps trust assessments and spent acceptance IDs; it never releases withdrawal/recovery restrictions. Ambiguous active Arr mappings withhold orphan verdicts; remote path semantics do not inherit the host's case rules.
- Schema-only refits require intact discarded-checkpoint and assessment receipts; damaged trust data stays fail-closed. Preserve admission evidence and keep provisional calibration diagnostics separate from acceptance utility.
- Provisional fixed-mixture refreshes compare the same frozen predictors, calibration rows and reference time at the incumbent's coefficients. Require strict improvement and the existing operational safety gates; do not consume acceptance identities or promote ranking trust. `SchemaUpgradeAdmissionTests` covers adoption, harmful updates, replay, persisted evidence and legacy snapshot compatibility.
- Learned final-refit checkpoints must retain the weights and bias actually evaluated with fitting-only normalization and imputation. Eligible calibration data may select a checkpoint but must never enter gradient updates; independent acceptance data remains outside training and checkpoint selection. Keep the established bounded behavior when usable calibration is absent.
- Fit collaborative imputation only from explicit, finite fitting evidence, including known zero support; never use unavailable inputs or validation members as observations. Recompute its genre interaction with the same pinned model prior in training and inference. Operating-policy upgrades preserve reservation digests and skip unchanged inputs without usable calibration.
- Journal overlays must distinguish pending attempts from committed model diagnostics. Match the selected diagnostic revision to the loaded checkpoint while retaining cumulative identity reservations and recovery restrictions; a serving-policy mismatch must not discard an otherwise valid spent-identity receipt.

### Running Tests

```bash
# Run all tests
dotnet test

# Run with verbose output
dotnet test -v normal

# Run specific test class
dotnet test --filter "FullyQualifiedName~BackupServiceTests"

# Run specific test
dotnet test --filter "FullyQualifiedName~CreateBackup_IncludesAllSettings"
```

### End-to-End Tests

The `dotnet test` suite above covers logic in isolation. A separate
**end-to-end suite** (`test/e2e/`) runs the built plugin inside a real
Jellyfin 12 container with mock Radarr/Sonarr/Seerr servers, and drives it the
way a user would: settings, scheduled-task modes, backup import/export, trends,
trash, and every dashboard tab (including the unsaved-changes dialog and log
download). It also covers hardening / edge cases (broken backups, invalid URLs,
traversal guards, out-of-range values).

Requires Docker + Docker Compose and Node 26+ (no host ffmpeg needed, media is
generated inside the container).

```bash
# One command: build plugin → start stack → set up → run all tests → tear down
bash test/e2e/scripts/run.sh

# Faster iteration (reuse the last build)
bash test/e2e/scripts/run.sh --no-build

# Leave the stack running afterwards to poke around (http://localhost:8096)
bash test/e2e/scripts/run.sh --keep

# Interactive Playwright UI runner
bash test/e2e/scripts/run.sh --ui
```

It runs automatically on every PR via `.github/workflows/e2e.yml`. See
[`test/e2e/README.md`](test/e2e/README.md) for architecture and
[`test/e2e/COVERAGE.md`](test/e2e/COVERAGE.md) for the coverage matrix.

The fast browser fixture suite uses `test/e2e/playwright.ui-fixtures.config.ts`
and `test/e2e/tests/ui-primitives.fixture.spec.ts`. Run `npm run test:fixtures`
from `test/e2e/` with Chromium and WebKit installed. It checks the shipped UI
sources with a stubbed API, including modal focus, card identity, narrow layouts,
themes and reduced motion, without starting Docker. Live Jellyfin integration
remains covered by the main E2E suite.
The dedicated configuration runs the documentation guard before Chromium and
WebKit. Fixture specs stay separate from the Jellyfin-backed UI project and do
not wait for its API or server setup.

E2E temporary accounts use `test/e2e/setup/playlist-fixture.ts` to remove their own
recommendation playlists before account deletion; Discovery fixtures isolate playlist sync.
`test/ui/tests/e2e-canary-fixture.test.ts` checks the actual E2E filesystem helpers:
pre-cleanup planting snapshots must retain every recorded file and its exact content.

#### Discovery tab coverage (official Trakt plugin only)

The Discovery home-page tab is built into the plugin, so the e2e suite needs no
third-party tab or injection plugin. `scripts/stage-external-plugins.sh` downloads
only the **official Jellyfin Trakt plugin** (latest release, resolved via the
GitHub API) and stages its DLLs + a generated `meta.json` into the config volume,
because the Helper's "source Trakt through the official plugin" mode reads that
plugin's configuration file. `global-setup` enables the Discovery user-access
toggle and seeds the official plugin's `Trakt.xml`, and the `ui-setup` Playwright
project (`tests/discovery._ui-setup.ts` → `setup/discovery-config.ts`) re-applies
the toggle before the ui specs, because the `api` project runs first and overwrites
it. The one-shot `ui-setup` is still not enough on its own: ui specs that run
before `discovery-native-tab` (`arr*`, `interactions`, `recommendations`) save the
full config form and set `DiscoveryUserAccessEnabled=false` mid-phase, so
`discovery-native-tab.ui.spec.ts` re-asserts the config in its OWN `beforeAll`
(via the shared `ensureDiscoveryConfigured`) and polls `/Discovery/My` until it
stops 403ing. Turning a trampled-access setup race into a loud failure instead of
a silent mount timeout.

The native Discovery specs explicitly select both `desktop-legacy` and `modern`
layouts. They exercise logout through Jellyfin's production logout path, retained
panel refresh, access revocation, Home reload, and navigation from a cold dashboard.
Interactive login has separate desktop and 390px drawer coverage, without reloading
or seeding browser credentials. Drawer coverage opens the sidebar entry before any
native-tab click. Jellyfin's modern desktop layout uses header navigation instead
of a drawer, so sidebar tests set their viewport before loading the application.
The drawer opener matches `Open Menu` exactly, excludes `User Menu`, and checks
the open drawer's Home link and visible Discovery entry. A desktop-to-drawer
transition also checks late mounting without a refresh.
The isolated client lifecycle tests run the shared lifecycle, native tabs, and Discovery scripts together and cover
delayed responses, account replacement, and visibility changes without manually
calling their internal bootstrap functions. Rapid selections deliberately overlap
Jellyfin's delayed tab completions; drawer coverage includes late Home-link attributes
and non-bubbling view events on an unchanged route.

**No version pinning. Always latest, by design.** CI and the nightly run resolve
the newest published release of the official Trakt plugin on every run. This is
intentional: Jellyfin Helper must stay compatible with the latest plugin, and the
nightly is the tripwire. If an upstream update breaks the integration, that
surfaces as a red `trakt-official-plugin` or `discovery-native-tab` spec so it can
be fixed, rather than being masked by a frozen pin. Do not add `*_RELEASE` /
`*_ASSET` pins to the workflows. The only non-pinning knob is a token to lift the
GitHub API rate limit:

```bash
# Latest is always used; GITHUB_TOKEN only raises the unauthenticated API rate limit.
GITHUB_TOKEN=... bash test/e2e/scripts/run.sh
```

When a release asset cannot be resolved, `run.sh` aborts the run: the official
Trakt plugin is a hard prerequisite for the Trakt layout specs. The
`JFH_E2E_EXTERNAL_PLUGINS` guard only makes those specs skip when Playwright runs
directly without staging.


### UI JavaScript Tests

A third suite (`test/ui/`) runs the **shipped** dashboard scripts
(`PluginPages/js/`, `js/client-lifecycle.js`, `js/discovery-sidebar.js`, `js/native-tabs.js`) in jsdom via Vitest, with a
stubbed `ApiClient`. It pins behavior that only exists in JavaScript e.g.
visibility rules, validators, tab switching, dialog flows. Runs without a container.

```bash
cd test/ui
npm install --ignore-scripts --no-audit --no-fund
npm test                # single run
npm run test:coverage   # run + coverage gate, fails below the mark
```

For behavioral-only local runs without instrumentation or report writes, set
`JFH_UI_NO_COVERAGE=1` before `npm test`. The pipeline's coverage command/default is unchanged.

It runs on every PR (`ui-tests` job in `.github/workflows/pr.yml`) and nightly.
See [`test/ui/README.md`](test/ui/README.md) for the suite map and
[`test/ui/CONTRIBUTING.md`](test/ui/CONTRIBUTING.md) for the rules.

`test/ui/tests/ensemble-effective.test.ts` pins current per-user coefficients,
Cold/Warm prior and provisional/verified status, Frozen/Neural suppression,
precise totals and bounded/stale diagnostic caches;
`discovery-lifecycle.test.ts` and browser fixtures protect request-time source switches.

Recommendation changes must preserve:

- One per-user mixture via `OperatingMixturePolicy.cs`, with immutable global Cold Start priors, personal Warm Start fitting and bounded usable-Neural participation during provisional retention.
- Shared v6/41-feature inference with Neural 41→82→96→48→24→1. Paired predictors/coefficients, permissions, child safety and versioned scoring goldens remain intact.
- Coherent semantic metadata must retain coordinate units, own/parent provenance and self-excluded historical inputs; audience preference never replaces child certification policy.
- Separate fitting, calibration and acceptance; only examined identities may be spent. Oversized fresh blocks need outcome-independent, restart-safe progress; provisional serving is not verified ranking.
- Atomic publication, retained working models, bounded verified history and replay-safe journal/ledger recovery. Disposal stops publication before eviction deletes files; older-assessment safety receipts survive revision guards.
- Disabled/deleted-user cleanup, including fileless caches; current-user diagnostics must match the scoring snapshot.
- Regression tests for Cold/Warm Start, replay, failed refreshes, restart and IO/configuration races. Browser tests use controlled clocks, not fixed waits.

### Test Structure

Tests mirror the source structure:

`TestFixtures/TestMockFactoryTests.cs` checks null-argument diagnostics and immediate
read/mutate callback behavior in the shared configuration mock factory.

```text
Jellyfin.Plugin.JellyfinHelper.Tests/
├── PluginServiceRegistratorTests.cs      # DI-container smoke test: every registered service must resolve
├── PluginTests.cs                        # Bootstrap: Instance publishing, GetPages, UpdateIndexHtml idempotency, OnUninstalling cleanup guards
├── Api/                           # Controller tests
│   ├── ArrIntegrationControllerTests.cs
│   ├── ArrIntegrationControllerExtendedTests.cs      # Index bounds, 502 with named instance, trash exclusion, partial-config 400 contract
│   ├── BackupControllerTests.cs
│   ├── BackupControllerExtendedTests.cs               # Malformed JSON → 400, null body, chunk-loop MaxSize defence, whitespace-only body
│   ├── BackupControllerErrorHandlingTests.cs          # Service-layer failures surfaced as the right status codes (mocked IBackupService)
│   ├── ConfigurationControllerTests.cs               # Key-masking: non-empty → fixed-length mask sentinel, empty stays empty, sentinel preserves stored key, PluginLogLevel TOCTOU
│   ├── ConfigurationControllerCodecCardOrderTests.cs  # PUT /Configuration/CodecCardOrder: GET normalized order, null body / unknown / duplicate / >32 → 400, empty → canonical
│   ├── ConfigurationRequestValidatorCodecCardOrderTests.cs  # ValidateCodecCardOrder branches: null/empty valid, unknown, duplicate, >32, >64-char, blank entry
│   ├── ConfigurationResponseTests.cs                 # ConfigurationResponse.FromConfig + MaskedArrInstanceConfig: masking, field pass-through, real key never in response
│   ├── DiscoveryControllerTests.cs
│   ├── DiscoveryControllerExtendedTests.cs           # Seerr users/services, request submission, filter logic, feedback-store error paths
│   ├── FolderBrowserControllerTests.cs               # Root/list/validate flows and library-path resolution
│   ├── ResponseDtoTests.cs                           # Default values, round-trip, null-safety and collection-default coverage for all 17 typed response DTOs
│   ├── ModelBindingLogFilterTests.cs                 # IAsyncActionFilter contract; Order = int.MinValue lock; drives filter directly
│   ├── PingControllerTests.cs                        # 200 with { ok, plugin, version }
│   ├── RecommendationControllerTests.cs
│   ├── RecommendationControllerDiagnosticsTests.cs      # GET /Recommendations/Diagnostics/Ensemble: 200 populated DTO, Available=false on null, 503 when deactivated
│   ├── RecommendationRankingDiagnosticsTests.cs         # Cache-only ranking diagnostics; never generate on a miss
│   ├── MetadataDiagnosticsControllerTests.cs           # Read-only bounded source/cache health and 41-coordinate imputation, without fitting or history writes
│   ├── TrashControllerTests.cs
│   ├── TraktOfficialPluginControllerTests.cs           # OfficialPluginStatus mirrors the reader's presence probe (true/false)
│   ├── SimklOfficialPluginControllerTests.cs           # OfficialPluginStatus mirrors the reader's presence probe; admin-only route
│   ├── UserActivityControllerTests.cs
│   ├── UserDiscoveryControllerTests.cs
│   ├── UserDiscoveryControllerAccessEnabledTests.cs  # Access gate ENABLED - request validation and permission surfaces
│   ├── UserDiscoveryImpressionTests.cs               # Bounded opaque deliveries, exact per-user snapshots, duplicate intents, sorted reserve backfill, ownership, expiry and persistence failures
│   ├── UserDiscoveryControllerSubmitTests.cs         # SubmitMyRequest + DismissItem with gate ENABLED
│   ├── UserDiscoveryControllerSimklTests.cs          # SIMKL endpoints: 403/401 gates, states, syncing only on POST, result caps
│   ├── UserDiscoveryControllerTraktTests.cs          # Trakt read endpoints: official-plugin-absent/master-switch 403 gates, linked/not-linked envelope, mid-fetch link lapse, authentication requirement
│   ├── TraktDiscoveryDtoTests.cs                     # Trakt linked/unlinked envelope DTO: defaults, result carriage, JSON round-trip
│   └── ...
├── Configuration/                 # Config serialization tests
│   ├── PluginConfigurationSerializationTests.cs
│   ├── CodecCardCatalogTests.cs    # Canonical order + Normalize (dedupe, drop unknown, append missing) + IsKnown
│   ├── PluginConfigurationCodecCardOrderTests.cs  # CodecCardOrder null-guard, default empty, XmlSerializer round-trip, legacy XML
│   └── TaskModeTests.cs
├── PluginPages/                   # HTML composition tests
│   ├── ConfigPageTestBase.cs      # Shared base loading configPage.html + README
│   ├── ConfigPageHtmlTests.cs     # Top-level page structure + README hygiene
│   ├── ConfigPageTemplateTests.cs # Template shell / placeholder / metadata
│   ├── MainHtmlTests.cs           # Main.js: bootstrap, tab switching, page lifecycle
│   ├── SharedHtmlTests.cs         # Shared.js: API wrappers, i18n, formatting, tree
│   ├── OverviewHtmlTests.cs       # Overview tab
│   ├── CodecsHtmlTests.cs         # Codecs tab (donut charts, path map)
│   ├── HealthHtmlTests.cs         # Health tab (orphan/missing detection)
│   ├── TrendsHtmlTests.cs         # Trends tab (growth timeline + insights)
│   ├── SettingsHtmlTests.cs       # Settings tab (task modes, trash, Seerr)
│   ├── LogsHtmlTests.cs           # Logs tab (viewer, auto-refresh, download)
│   ├── ArrIntegrationHtmlTests.cs # Arr tab (Radarr/Sonarr/Lidarr wiring)
│   ├── DiscoverHtmlTests.cs       # Recommendations tab surface structure
│   ├── RecommendationsHtmlTests.cs# Recommendations.js: cache, XSS, popup, TTL
│   └── FolderBrowserHtmlTests.cs  # Server-side folder picker dialog
├── ScheduledTasks/                # Task execution tests
│   ├── CleanTrickplayTrashExclusionTests.cs              # Trash folder excluded from trickplay scan
│   ├── CleanTrickplayTraversalRegressionTests.cs        # Real delete/trash moves, Overview counters, and disappeared/lazy-failing directory scans
│   ├── CleanOrphanedSubtitlesTaskProcessLocationTests.cs # ProcessLocation: library setup, GetDirectories, file-leaf enumeration
│   ├── CleanOrphanedSubtitlesTaskDirectDeleteTests.cs   # Direct File.Delete path: success, failure, trash-path fallthrough, nested enumeration errors
│   ├── HelperCleanupTaskErrorHandlingTests.cs           # Per-step failure isolation: one failing cleanup step must not abort the rest
│   ├── RecommendationsTaskErrorHandlingTests.cs         # Engine/training failures logged and swallowed so the task run completes
│   ├── RepairLinksTaskTests.cs                           # Dry-run flag, cancellation, progress reporting; no filesystem I/O
│   ├── RecommendationsTaskTests.cs
│   ├── UserActivityUpdateTaskTests.cs
│   ├── CleanupCancellationTests.cs             # CancellationToken propagates: pre-cancelled token throws OperationCanceledException in all three cleanup task types (EmptyFolders, Trickplay, OrphanedSubtitles); plus mid-enumeration cancellation aborts the directory walk promptly instead of after full traversal
│   └── ...
├── Services/
│   ├── DateTimeNormalizationTests.cs      # UTC coercion helper: guards against Local→SpecifyKind bugs in cache timestamps
│   ├── FileSystemHelperErrorHandlingTests.cs # Directory-size walk skips entries whose Length throws (Windows-gated) and swallows access-denied
│   ├── LibraryPathResolverErrorHandlingTests.cs # GetFullPath fallback returns the original path when normalization throws
│   ├── LibraryPathResolverAllowedRootTests.cs # IsUnderAllowedRoot: directory-boundary prefix match, mixed separators, platform casing; IsAllowed/GetLibraryRootScope nested-exclusion denial
│   ├── LibraryRootScopeTests.cs    # LibraryRootScope carrier: stores allowed/excluded roots, rejects null arguments
│   ├── PathComparisonTests.cs      # PathComparison: comparison/comparer match the platform case convention
│   ├── TmdbLibraryMapperTests.cs   # BuildTmdbKeySet/TryGetTmdbId: media-type keying, non-positive/invalid id rejection, dedup
│   ├── VirtualItemDetectorTests.cs # IsVirtual: virtual flag, empty path, plugins-path containment with sibling-boundary and platform-casing guards, real library under data stays owned
│   ├── LibraryUserAccessTests.cs # Real host tag initialization and library scope captured before bounded ID predicates
│   ├── Activity/                  # User activity service tests
│   ├── Arr/                       # Arr integration tests
│   │   └── ArrIntegrationServiceTests.cs               # Timeout → LogWarning (not LogError); parity with TestConnectionAsync
│   ├── Backup/                    # Backup/restore tests
│   │   ├── BackupServiceTests.cs                       # Validation, sanitization + credential contracts: ContainsSecrets, CredentialsChanged, audit Warning
│   │   ├── BackupServicePerformanceTests.cs
│   │   ├── BackupServiceRestoreConfigTests.cs          # RestoreBackup round-trip: language fallback, clamping, task-mode rejection, credential preserve/overwrite
│   │   ├── BackupServiceErrorHandlingTests.cs          # Redaction loops, partial-apply warn+rethrow, JSON save/load dir-create and size/corrupt guards
│   │   ├── BackupSanitizerArrInstancesTests.cs         # Arr-instance credential redaction across multiple configured instances
│   │   ├── BackupValidatorSecurityTests.cs             # SECURITY: trash-path null-byte/newline injection and script-pattern guards
│   │   ├── BackupSanitizerTests.cs                     # Timeline-trimming path: under-limit no-op, over-limit trims to MaxTimelineDataPoints, newest points kept, result sorted ascending
│   │   ├── BackupCodecCardOrderTests.cs                # Codec order: sanitize drops unknown/oversized/dup + cap, validate warns-on-unknown/errors-on->64, no-field clean, Create→Restore round-trip, CredentialsChanged untouched
│   │   └── BackupValidatorTests.cs                     # SeerrCleanupAgeDays range (null=absent, 0=immediate, negative=error, >Max=error); CreatedAt timezone warnings (Unspecified emits warning, Utc/Local silent)
│   ├── Cleanup/                   # Cleanup task tests
│   │   ├── TrashControllerAccessTests.cs  # CheckAccess API endpoint tests (permission probing)
│   │   ├── TrashControllerRelocateTests.cs # Trash path relocation API endpoint tests
│   │   ├── TrashServiceAccessTests.cs     # CheckPathAccess permission probing tests
│   │   ├── TrashServiceGuardTests.cs      # Defense-in-depth: prevent re-trashing items already in trash
│   │   ├── TrashServicePathLengthTests.cs # ResolveCollision stays within OS MAX_PATH (Windows 259 / Linux 4095)
│   │   ├── TrashServiceRelocateTests.cs   # RelocateTrashContents unit tests (move, collision, safety)
│   │   ├── TrashServiceFailureTests.cs    # Delete failures counted as Failed not Deleted (Windows-gated IO error simulation)
│   │   ├── TrashServiceInternalHelpersTests.cs # TruncateToSize / MeasureString / ExtractOriginalName / TryParseTrashTimestamp edge cases
│   │   └── TrashServicePathAccessTests.cs # Permission-denied branches of CheckPathAccess/GetTrashSummary/GetTrashContents (deny ACL / UnixFileMode, root-bypass probe)
│   ├── Common/                    # Shared cross-service helper tests
│   │   ├── AtomicFileTests.cs             # UTF-8 no-BOM, temp-file cleanup, transient-IO retry, async CancellationToken
│   │   ├── BatchFallbackHelperTests.cs    # try-batch/fall-back: cancellation propagates, non-fatal exceptions degrade gracefully
│   │   ├── ExceptionExtensionsTests.cs    # IsFatal: OOM + StackOverflow → true; all other exception types → false
│   │   ├── LanguageIdentityTests.cs       # Canonical code resolution, display names, tag cleaning, flag words
│   │   ├── HttpResponseReaderTests.cs     # Size-bounded read: under/at/over limit (EOF probe at exact limit), Content-Length fast-reject, null, cancellation
│   │   ├── ProviderRequestCoordinatorTests.cs # Shared Retry-After, user isolation, bounded response ownership/queue/scopes and cancellation
│   │   ├── ProviderUriTests.cs # URI-native reverse-proxy paths, idempotence and platform-independent endpoint resolution
│   │   ├── PluginDataManifestTests.cs       # Exact artifact selectors and real ancestry/link boundaries; foreign exports/media/keys stay outside ownership
│   │   ├── PluginDataCleanerTests.cs        # Uninstall retention by unresolved owner, independent inspection failures and real reparse races
│   │   ├── ResourceBudgetTests.cs          # Non-destructive full-batch/model/Trakt capacity deferral and invalid-bound guards
│   │   ├── RuntimeResourceSamplerTests.cs  # Fresh host/cgroup-ancestor pressure, independent heap allowance and bounded GC fallback without forced collection
│   │   ├── LimitedStreamTests.cs          # Direct stream tests: capability flags, sync/async read paths, over-limit throw, NotSupported members
│   │   ├── SsrfGuardTests.cs              # Cloud metadata hosts blocked (incl. IPv6/case-insensitive); LAN/loopback/public allowed
│   │   └── ReparsePointGuardTests.cs      # Fail-closed guard: non-existent/real-dir throws, delete action never invoked, entry left unchanged
│   ├── ConfigAccess/              # Configuration access tests
│   ├── WebInjection/              # Request-time script injection tests
│   │   ├── DiscoveryScriptTagTests.cs      # Build() well-formed HTML, RemovalRegex round-trips, must not eat unrelated script tags
│   │   ├── IndexHtmlTransformerTests.cs    # Idempotent insert/remove, missing body anchor, version-independent removal
│   │   ├── ScriptInjectionStartupFilterTests.cs # GET/HTML/200 gates, body buffering, header stripping, never throws
│   │   ├── ScriptInjectionStaticFileTests.cs # Default file routing, relative script URLs, read only upgrades, conditional requests
│   ├── FolderBrowser/             # Server-side folder browsing tests
│   │   ├── FolderBrowserDtoTests.cs        # DTO defaults, mutability, reference-equality (guards against accidental record conversion)
│   │   ├── FolderBrowserServiceTests.cs    # GetRoots per-OS, ValidatePath (traversal/null-byte/access-denied), GetChildren (symlinks)
│   │   └── FolderBrowserServiceSecurityTests.cs # SECURITY: directory-traversal and access-denied enumeration guards
│   ├── Link/                      # Link repair tests
│   │   └── SymlinkHelperTests.cs           # Real-filesystem integration; graceful skip without privileges; meta-test ensures Linux CI runs the branch
│   ├── PluginLog/                 # Plugin log tests
│   ├── Security/                  # Secret protection tests
│   │   └── SecretProtectorTests.cs                     # Roundtrip, idempotency, legacy plaintext passthrough (lazy migration), empty handling, fail-closed on undecryptable blob
│   ├── Seerr/                     # Seerr integration tests
│   │   ├── SeerrIntegrationServiceTests.cs             # Connection/cleanup contract; FormatException guard: non-ASCII/spaced API keys must not throw
│   │   ├── SeerrIntegrationServiceErrorHandlingTests.cs # Cancellation-vs-timeout paths, null-results fail-closed, CRLF header-injection guard
│   │   ├── SeerrMediaDetailsTests.cs
│   │   ├── SeerrRequestPageTests.cs                    # Null-coalescing on Results; non-null same-reference contract; reassignment clears to empty
│   │   └── Discovery/            # Seerr Discovery tests
│   │       ├── DiscoveryCacheServiceTests.cs            # Disk/memory snapshots; bounded single-writer waits, cancellation and safe deferred disposal
│   │       ├── DiscoveryCacheServiceConstructionTests.cs # Constructor guards and directory-creation behaviour
│   │       ├── DiscoveryDismissalIdentityStoreTests.cs   # Independent durable identities, bounded ownership/storage, cold-read recovery and transactional publication
│   │       ├── DiscoveryFeedbackStoreTests.cs          # Typed receipt recovery, dependent watches, bounded backpressure and atomic training views
│   │       ├── DiscoveryImpressionStoreTests.cs        # Generation vs real impressions, frozen features, response-window censoring and durable write failures
│   │       ├── CertificationResolverTests.cs          # Movie/TV country certificates, malformed/unknown data, adult latching and individual Jellyfin account limits
│   │       ├── DiscoverySelectionTests.cs             # Relevant varied pools, source-rank preservation and honest cold-start scores
│   │       ├── PersonalDiscoveryRetrievalTests.cs      # Title-balanced personal seeds and fair bounded detail dispatch
│   │       ├── ExternalAvailableMetadataTests.cs      # Collection IDs, keywords/studios and observed-feature imputation masks
│   │       ├── ExternalContentFitTests.cs            # Semantic keyword parity, unknown means and immutable confirmed predictions
│   │       ├── DiscoveryFeedbackStoreConstructionTests.cs # NormalizeMediaType defaults, directory creation, graceful save degradation
│   │       ├── DiscoveryFeedbackExampleBuilderLabelTests.cs # Label assignment, latest-interaction timestamp, people-similarity parity
│   │       ├── DiscoveryFeedbackFeatureCompatibilityTests.cs # Current-capture fidelity, legacy evidence reconstruction, unchanged outcome age and model-owned imputation
│   │       ├── SeerrDiscoveryServiceGenerationTests.cs   # Generation guards, scoped routing/exclusions and shared warmup/scoring certification, cancellation and deferral
│   │       ├── SeerrDiscoveryServicePersistenceFailureTests.cs # Feedback/cache persistence failures degrade gracefully
│   │       ├── TmdbGenreMapReverseLookupTests.cs         # Reverse id→name lookup: known ids, unknown fallthrough
│   │       ├── DiscoveryRecommendationTests.cs         # DTO setter guards: Score/TmdbRating/Popularity clamp, non-finite→0
│   │       ├── DiscoveryRegressionTests.cs              # v2.1.0.3 regressions (ServerId=0, profile dedup, MissingMethodException)
│   │       ├── ExternalCandidateFeatureBuilderTests.cs  # inference↔training feature parity (genre-exposure + popularity skew)
│   │       ├── ExternalCandidateFeatureBuilderExtendedTests.cs # Null guards, case-insensitive people matching, null EffectiveReleaseDate → 0.5 RecencyScore, TV/movie branch coverage
│   │       ├── ExternalCandidateFeatureImputationTests.cs # Continuous placeholders → training means, bools stay false, computed features untouched, null/wrong-length means = legacy constants
│   │       ├── NullableDateTimeConverterTests.cs        # Empty-string / malformed TMDb dates degrade to null instead of JsonException
│   │       ├── ParentalRatingHelperTests.cs
│   │       ├── SeerrDiscoveryDtoTests.cs                # DTO wire contract: property names, defaults, round-trip
│   │       ├── SeerrDiscoveryServiceTests.cs
│   │       ├── SeerrDiscoveryServiceHelperTests.cs      # Pure-static helpers: StampMediaType, BuildGenreIdList, GetPrimaryLanguageForDiscovery
│   │       ├── SeerrDiscoveryServiceHttpTests.cs        # HTTP surface via scripted HttpMessageHandler: SubmitRequestAsync, GetServiceInfoAsync, user resolution, permissions
│   │       ├── SeerrTitleStatusTests.cs                 # Matching ID/type, active standard requests, ownership, untracked titles and malformed status rejection
│   │       ├── SeerrDiscoveryGenerationTests.cs         # Task-mode orchestration: Deactivate short-circuits, DryRun never writes feedback, cancellation propagates
│   │       ├── SeerrDiscoveryServiceUserResolutionTests.cs # FindSeerrUserByJellyfinId, BuildAllowedProfileList
│   │       ├── SeerrDiscoveryReconcileTests.cs         # ReconcileRequestedItemsAsync: records+marks cached items also requested out-of-band, per-user, media-type normalization, all fail-safe/pagination branches
│   │       ├── SeerrDiscoveryReconcileFailureTests.cs  # Reconcile fail-safe catches: throwing feedback store (read and write) and an invalid Seerr URL reached after the roster was cached
│   │       ├── SeerrDiscoveryServiceReasonTests.cs      # DetermineReason branches, threshold gates, priority ordering
│   │       ├── SeerrDiscoveryExternalScoringTests.cs    # External scoring, current parental-policy/certification guards, forced request refresh, detail-cache isolation/expiry and provider failures
│   │       ├── SeerrDiscoverySimklFilterTests.cs        # SIMKL-watched titles stay out of generated, externally scored and cached lists
│   │       ├── SeerrPermissionExtensionsTests.cs        # SECURITY: HasPermission zero-flag, admin bypass, per-media-type flags, null-user throws
│   │       └── TmdbDiscoverItemTests.cs                 # GenreIds null-coalesce, DisplayTitle fallback chain, EffectiveReleaseDate TV/movie, JSON round-trip
│   ├── Statistics/                # Statistics service tests
│   │   ├── MediaStatisticsResultTests.cs # Aggregate totals and dictionary rollups
│   │   ├── MediaStatisticsResultLanguageTests.cs # Audio/subtitle language and watched aggregates
│   │   ├── MediaStatisticsServiceTests.cs # Library scanning, trickplay sizing, cycle guards
│   │   ├── MediaStatisticsServiceOrphanTests.cs # #405: recursive AV presence, exclusions, Arr placeholders, unresolved trees and optional ownership
│   │   ├── ArrOrphanProtectionServiceTests.cs # Scoped Arr fetches, partial/nested remapping, remote path semantics, failures and cancellation
│   │   ├── OrphanProtectionSnapshotTests.cs # Positive ownership, ancestor/descendant boundaries, scoped uncertainty and platform paths
│   │   ├── MediaStatisticsServiceBitrateTests.cs # Bitrate tier thresholds, absolute measurement, legacy mapping
│   │   ├── MediaStatisticsServiceLanguageTests.cs # Audio/subtitle language extraction, track labels, variant collapsing
│   │   ├── MediaStatisticsServiceTvShowTests.cs # TV show structure and orphaned-metadata handling
│   │   ├── MediaStatisticsServiceWatchedTests.cs # Watched status extraction (disabled users excluded)
│   │   ├── MediaStatisticsUserDataSourceTests.cs # Enabled-user selection, batch-first lookup, partial-map fallback and isolated failures
│   │   ├── StatisticsCacheServiceTests.cs # Persisting and loading cached statistics results
│   │   ├── WatchedUserDetailTests.cs # WatchedUserDetail DTO defaults and JSON round-trip
│   │   └── MediaStatisticsServiceTrashPathResolutionTests.cs # Trash-path resolution and BuildItemLookup case-insensitive keying / empty-path skip
│   ├── Timeline/                  # Growth timeline tests
│   │   ├── GrowthTimelineSymlinkTests.cs  # ReparsePoint guard prevents StackOverflow on circular symlinks
│   │   ├── GrowthTimelinePersistenceFailureTests.cs # Baseline save/load failures degrade gracefully without throwing
│   │   ├── LibraryInsightsServiceTraversalTests.cs  # Directory-walk over a real tree with a scripted IFileSystem for sizes/timestamps
│   │   ├── LibraryInsightsResultTests.cs  # Null-coalescing setters; defaults safe to enumerate; reassignment-to-null clears to empty
│   │   └── TimelineAggregatorTests.cs     # Unit tests for DetermineGranularity boundary conditions (daily/weekly/monthly/yearly thresholds), GenerateBucketStarts bucket spacing, IsDayBased detection and MergeDailySeries.
│   ├── Simkl/                     # SIMKL discovery source tests
│   │   ├── SimklApiTests.cs               # Base-url defaults and override rules
│   │   ├── SimklApiClientTests.cs         # Request shapes, lenient parsing, outcomes, rate limits, one-at-a-time account calls, token never logged
│   │   ├── SimklRateLimitHandlerTests.cs  # Which 429 bodies change Retry-After; body stays readable
│   │   ├── SimklHistoryStoreTests.cs          # Saved history: restart, corrupt/unreadable files, on/off switch, 30-day rule, deletion and cleanup
│   │   ├── SimklHistorySyncServiceTests.cs    # When SIMKL is called, what a full or incremental sync saves, waits, account switches, 30-day countdown, id lookups, user states
│   │   ├── SimklWatchedSetTests.cs            # Which statuses hide a title and how TMDb, IMDb and TVDB ids match
│   │   ├── SimklSuggestionBuilderTests.cs     # Which watched titles count as liked, how suggestions are scored, merged and interleaved
│   │   ├── SimklMapperTests.cs                # Media types, safe links, dropped titles, anime movies wait for Seerr's IMDb id
│   │   ├── SimklDiscoveryServiceTests.cs      # Content of both lists, caching and refresh times, failures and limits, slow builds, account switches, posters
│   │   ├── SimklStubHandler.cs            # Delegate-backed HTTP handler shared by the SIMKL tests
│   │   └── External/                      # Official-SIMKL-plugin reader tests
│   │       └── OfficialSimklPluginReaderTests.cs # Login states (usable/expired/outdated/missing/unknown), UTC expiry, hostile or changed config, token never printed
│   ├── Trakt/                     # Trakt discovery source tests
│   │   ├── TraktMapperTests.cs            # Typed mapping, rank offsets and response acquisition times preserved across reversed publication
│   │   ├── TraktCacheServiceTests.cs      # Per-user personal + global trending get/set, TTL expiry, invalidation, per-user isolation
│   │   ├── TraktApiTests.cs               # Base-url resolver: production default + no trailing slash
│   │   ├── TraktDiscoveryServiceTests.cs  # Orchestration: enable/link guards, cache-hit short-circuit, personal + trending fetch->map->seam->cache, RefreshAll warms linked users
│   │   ├── TraktPersonalSourceServiceTests.cs # Source lifecycle: official-token resolve, null-config guards, cheap link check, warm population, no own app
│   │   └── External/                      # Official-Trakt-plugin reader tests
│   │       ├── OfficialTraktPluginReaderTests.cs # Presence probe never throws; read-only token lookup matches on user id; skips expired/empty tokens; LOCAL-time expiry handling; namespace-agnostic parse; fails closed on missing/malformed/XXE/oversize config; dedupes linked users; leaves file unchanged
│   │       └── OfficialTraktPluginGuidsTests.cs # Pins the foreign plugin id (4fe3201e-…) + config file name (Trakt.xml) so a silent change to either is caught
│   └── Recommendation/            # Recommendation engine tests
│       ├── Engine/                # Core engine logic tests
│       │   ├── CollaborativeFilterTests.cs
│       │   ├── ContentAffinityResolverTests.cs         # ResolveSeriesStatus train/serve parity; non-fatal exception fallbacks
│       │   ├── ContentScoringTests.cs
│       │   ├── ContentScoringGenreEngagementTests.cs   # ComputeGenreEngagement: empty genres/history → neutral; familiarity/completion/abandon rate with matching genre history; per-genre confidence shrinkage (single sample damped, many samples trusted); cached GenreEngagementContext bit-identical to direct (engagement + genre rating); ComputeSeriesAffinity: non-series → 0
│       │   ├── DiversityRerankerTests.cs                # Evidenced-interest exploration, minority lanes, suitable-score floors and scarce-match backfill
│       │   ├── EngineDiscoveryWatchedStatusTests.cs     # TrainStrategy marks favorited movies/series watched with the correct media type
│       │   ├── EngineIdfRarityTests.cs                  # Captured local/provider genres share exact rarity formulas across batch, live scoring and training
│       │   ├── EngineLibraryMetadataTests.cs           # BuildLibraryItemMetadata (Movie/Series studios/tags, empty-skip) via TrainStrategy; GetEnsembleDiagnostics (ensemble non-null, non-ensemble null); featureMeans switch arms
│       │   ├── EngineBoxSetTests.cs                   # BuildWatchedBoxSetCounts, ComputeCollectionProgressionBoostLive (train/serve parity)
│       │   ├── EngineBoxSetLookupTests.cs             # Sparsity guarantee, fail-soft on corrupted metadata, mutability contract
│       │   ├── CollectionMembershipResolverTests.cs    # Linked BoxSets, legacy fallback, candidate scope and provider failures
│       │   ├── CollectionContinuationCatalogTests.cs   # Next-part ordering, scoped/unresolved pipeline gaps and historical exclusion
│       │   ├── EngineStaticHelpersTests.cs           # Pure static helpers: episode counting, language parse/dedupe, billing-weight filtering
│       │   ├── EngineCommunityPopularityTests.cs      # BuildCommunityPopularityMap: batch and live paths produce identical output
│       │   ├── EngineEpisodicWatchHistoryTests.cs     # Episodic watch history must contribute people/studio signals via SeriesId fallback when ItemId is absent from peopleLookup/candidateLookup
│       │   ├── EngineExceedsMaxRatingTests.cs         # Parental-rating gate - null max = unrestricted, missing rating = REJECT, inclusive boundary
│       │   ├── EngineHelperTests.cs                   # Pure-static internal helpers untestable end-to-end
│       │   ├── EngineFeatureSnapshotTests.cs           # Selected-only snapshots preserve exact scoring-time inputs without rescoring all candidates
│       │   ├── EngineContentFitTests.cs               # Full-pipeline thematic ranking, Shonen-only exploration and long unseen series without private fixtures
│       │   ├── TitleInterestEvidenceTests.cs           # Positive title units, person/content context, legacy vectors and missing-input imputation
│       │   ├── ProducerPreferenceProfileTests.cs       # Independent company/title coverage, genre/story context and truthful metadata availability
│       │   ├── RecommendationPrecisionScenarioTests.cs # Original Anime, children, mixed-interest and personal format-mix acceptance cases
│       │   ├── MediaTypeBalanceTests.cs               # Completed-runtime mix, title-balanced fallback, sparse evidence and resume/duplicate invariance
│       │   ├── MovieSequencePolicyTests.cs            # Verified movie prerequisites, selected-slot substitution, permission/progress boundaries and standalone exemptions
│       │   ├── EngineRankingDiagnosticsTests.cs        # Bounded detached traces, never independent feedback
│       │   ├── ContentFitProfileTests.cs              # Unclassified adult-family/children's interests, independent format checks and cutoff-safe genre provenance
│       │   ├── ContentDescriptorTests.cs              # Evidence-based Anime/live-action/format classification; uncertain or conflicting data stays unknown
│       │   ├── TitleMetadataSnapshotTests.cs          # Immutable Seerr metadata, stable IDs and unknown-versus-empty fields
│       │   ├── ProviderKeywordTests.cs                # Immutable paired keyword identities and provider labels
│       │   ├── ProducerEvidenceTests.cs               # Provider/kind/ID production evidence, missing/empty fields and source expiry
│       │   ├── CreditRootBeforeAfterTests.cs           # Credit-source and parent-capture regressions
│       │   ├── CreditRootContractsTests.cs             # Identity, availability, billing and historical credit contracts
│       │   ├── ProducerConsumerParityTests.cs         # Producer identity parity across inference, historical reconstruction, reasons and diversity
│       │   ├── ProducerProvenanceBaselineReproTests.cs # Unqualified broadcaster/legacy labels never establish producer affinity
│       │   ├── TitleMetadataCacheTests.cs             # Scoped reverse aliases, field chronology, expiry-filtered saves and generation-aware bounded persistence
│       │   ├── SupplementalMetadataTests.cs           # Scoped supersession, field acquisition times, idempotent formats and independent-source conflicts
│       │   ├── SupplementaryTitleMetadataServiceTests.cs # Optional bounded ARR metadata acquisition and unavailable providers
│       │   ├── EngineExclusionTests.cs                # Excluded-library filtering drops items under excluded roots; provider-id (TMDb) fallback skips duplicate library entries of watched titles
│       │   ├── EngineFullPipelineTests.cs             # Cold-start and warm paths with real Movie instances; ghost-id, empty-library, two-user-gate coverage
│       │   ├── EngineInstanceTests.cs                 # GetRecommendations/TrainStrategy contract: user-not-found=null, cancellation, Math.Clamp guards, empty deployment
│       │   ├── EngineLanguageAffinityTests.cs         # ComputeLanguageAffinity/SubtitleLanguageAffinity: empty profile → 0.5 neutral; cross-feature isolation
│       │   ├── FeatureAffinityComputerTests.cs        # Shared content-affinity helpers (franchise/country/inherited-tag/writer/billing/IDF): empty/null → neutral, no divide-by-zero
│       │   ├── FeatureParityTests.cs                  # Train/serve parity for the 7 content features; SeriesCompletability + BillingWeight canonical formulas
│       │   ├── GenreExposureRampTests.cs              # Cold-start confidence ramp: 15-watch features == 0.5× 30-watch, saturates at threshold, empty vector → invalid/zero
│       │   ├── PreferenceBuilderTests.cs
│       │   ├── GenreNormalizerTests.cs                 # Localized genre identities, compound genres, unknown metadata and Unicode
│       │   ├── MultilingualGenreRegressionTests.cs      # Training/live parity, mixed provider IDs, inactive/repetitive and empty profiles
│       │   ├── ReasonResolverTests.cs                 # All DetermineReason branches + StripWatchedItemsForResponse; EngineConstants as contract
│       │   ├── ReasonAnchorContextTests.cs            # Default + explicit construction of the reason anchors
│       │   ├── SimilarityComputerTests.cs             # People-batch + per-item fallback; weighted PeopleSimilarity
│       │   ├── TemporalFeaturesTests.cs               # Day-of-week / hour-of-day / weekend affinity
│       │   ├── TrainingServiceTests.cs                # Process-wide TrainGate; tests serialised via ConfigOverride collection
│       │   └── Training/
│       │       ├── CollectionProgressionBoostTests.cs # Diminishing-returns formula 0.3+(n-1)×0.2; train/serve parity
│       │       ├── HistoricalRecencyTests.cs          # Prediction/watch-time recency, unchanged stored snapshots and separate temporal weight decay
│       │       ├── HistoricalLanguageFeaturesTests.cs # Dated/self-excluded language evidence and organic train/serve units
│       │       ├── TrainingDataBuilderTests.cs        # Deterministic observed signals and no fabricated cross-user negatives
│       │       ├── TrainingPipelineIntegrityTests.cs  # Prediction snapshots, historical leakage, shared permanent holdouts, model-specific imputation and independent baseline trust
│       │       ├── RecommendationChoiceBuilderTests.cs # Saved prediction boundaries, orphan episode identities, cutoff-safe targets and never-engaged alternatives
│       │       ├── RecommendationChoiceHistoryTests.cs # Identity aliases, latest outcomes, shared budgets, bounded persistence and dormant legacy rows without physical provenance
│       │       ├── ReplayIdentityRegressionTests.cs # Captured title/copy identity pairing, provider corrections and typed duplicate boundaries
│       │       ├── TrainingHistoryCacheTests.cs       # Build-scoped historical reuse, target/series exclusion isolation, uncached parity, cutoff/row bounds and cancellation
│       │       ├── TrainingNeighbourTimelineTests.cs   # Indexed overlap and neighbour-only intervals match exact-cutoff materialized sets
│       │       ├── TrainingDataBuilderOrganicTests.cs # Organic-example construction: label/weighting and per-example feature derivation
│       │       ├── PerUserTrainingDataBuilderTests.cs # Per-user isolation and leakage regression: UserId propagation, neutral interaction features, and series genre-engagement excluding its own watched episodes
│       │       ├── TrainingDataBuilderMetadataParityTests.cs # Watched-item studios/tags resolve from the live library (merged over cache) so training matches the serve path; null-map back-compat; series self-exclusion
│       │       └── TrainingFeatureComputerTests.cs    # Train/serve parity and prediction-time cutoffs for target and historical-series metadata
│       ├── Playlist/              # Playlist sync tests
│       │   ├── PlaylistExposureHistoryTests.cs # Dated publication, 14-day repeat utility and conservative persistence
│       │   ├── PlaylistPublicationChecksumTests.cs # Cross-process portable checksums, exact admitted bytes and unchanged legacy/pending evidence
│       │   ├── PlaylistPredictionCodecTests.cs # Lossless bounded prediction storage, legacy readback and corrupt-payload rejection
│       │   ├── PlaylistPublicationProofTests.cs # Original/delivered membership, bounded proof bytes and fail-closed owner/attempt/UTC validation
│       │   ├── RecommendationPlaylistServiceTests.cs
│       │   ├── RecommendationPlaylistServiceDeletionFallbackTests.cs # Fallback delete path + OperationCanceled rethrow
│       │   └── RecommendationPlaylistServiceSecurityTests.cs # SECURITY: path-escape guard on managed playlist folders
│       ├── Scoring/               # Strategy-specific tests
│       │   ├── ScoringStrategyTests.cs
│       │   ├── NeuralScoringStrategyTests.cs
│       │   ├── NeuralIntegrityTests.cs                  # Complete model schema, Adam checkpoints, fitting-only themes and coordinate-preserving clamps
│       │   ├── SchemaUpgradeAdmissionTests.cs           # Intact schema-only refits, fail-closed recovery and preserved admission/calibration diagnostics
│       │   ├── NeuralExplanationStateTests.cs            # Exact forward-score/state preservation and removal effects with raw/standardized model inputs
│       │   ├── ModelSnapshotTests.cs                     # Detached continuing fits, Adam isolation, immutable v6 predictors and inference parity
│       │   ├── LanguageFeatureImputationTests.cs           # Learned/Neural fitting-only priors, legacy refits/restart and normalization isolation
│       │   ├── FeatureDerivationContractTests.cs           # Forward-only cohort markers and retained legacy inputs
│       │   ├── RecommendationAuditRegressionTests.cs       # Raw imputation, undated opinions and genuine per-user discovery evidence
│       │   ├── TrainingObservationIdentityStoreTests.cs     # Durable alias/holdout roles and fail-closed migration
│       │   ├── ModelInputFeaturesTests.cs                   # Exact v6 inputs, bounded missing coordinates and fitting-only context means
│       │   ├── ContentFitConfidenceTests.cs               # Score-space confidence without extra ML coordinates or double application
│       │   ├── EnsembleAdmissionEvaluatorTests.cs        # Compatible observation views, independent calibration/acceptance and minority/incumbent protections
│       │   ├── ChoiceRankingAdmissionEvaluatorTests.cs    # Latest observed calibration labels, macro-user support, K=10/K=20 and minority/incumbent protection
│       │   ├── ChoiceRankingTrainingTests.cs              # Real learner and accepted-mixture reversal of an incorrect heuristic ranking
│       │   ├── OperatingMixturePolicyTests.cs             # 3.1.0.1 sigmoid/ramp reference, Cold/Warm prior extension and gradual bounded correction
│       │   ├── AcceptedModelStoreTests.cs                # Complete v6 bundle round trips, invalid coordinates/evidence and non-destructive storage failure
│       │   ├── AcceptanceObservationLedgerTests.cs       # Exact replay prevention beyond 1,000 IDs, migration, checksum failures and distinct-only growth
│       │   ├── ValidatedEnsembleLifecycleTests.cs        # Real promotion/rollback, fresh Neural evidence, persistent legacy suppression, restart, IO/configuration races and replay
│       │   ├── FeatureDiagnosticTests.cs                 # Every feature log slot/name/weight, including the legacy SeriesAffinity alias
│       │   ├── MarginalExplanationTests.cs                # Exact score-removal effects instead of logit gradients; derived interactions and genre penalties remain coherent
│       │   ├── EnsembleScoringStrategyAdvancedTests.cs # ScoreWithOffset, ApplyCohortFeedback, constructor guards
│       │   ├── EnsembleScoringStrategyNeuralTests.cs   # Neural sub-strategy blending and post-dispose degradation
│       │   ├── EnsembleScoringStrategyStateTests.cs    # State persistence/migration, bounded unique-observation maturity, replay-safe reload and IO failures
│       │   ├── EnsembleScoringStrategyTrainingTests.cs # Validation-loss dampening of alpha; quality-factor mapping
│       │   ├── EnsembleDiagnosticsTests.cs             # GetDiagnosticsSnapshot coherence: alpha within bounds, counts match, neural-enabled flag, frozen-gate case
│       │   ├── LearnedScoringStrategyStandardizationTests.cs # Feature standardization: mean/variance normalization and guards
│       │   ├── LearnedScoringStrategyLoggingTests.cs   # Training log lines and level selection
│       │   ├── LearnedScoringStrategyRobustnessTests.cs # NaN/degenerate inputs discarded, not applied
│       │   ├── StandardizationTransitionTests.cs      # Warm-start: crossing the standardization threshold rescales weights (not reset), finite weights/scores, learned ranking preserved, zero-variance guard
│       │   ├── StrategySelectorTests.cs                # Cohort router: exploration gate, deterministic hash bucketing, routing
│       │   ├── PerUserEnsembleRegistryTests.cs         # Cold/warm priors, durable retirement/ledger/recovery, shared-neural lifetime and pruning
│       │   ├── EnsembleBlendBoundsTests.cs             # Blend-bounds value: null-config defaults, configured pass-through, record equality
│       │   ├── PerUserGoldenDigestTests.cs             # Single-user per-user model reproduces the global fit (behaviour preservation)
│       │   ├── LearnedScoringStrategySeedTests.cs      # SeedFrom warm-start: copies weights/bias/standardization stats, identical scores, source independence
│       │   ├── NeuralFeatureImportanceTests.cs         # Weighted MSE permutation importance: predictive/harmful features, temporal weights, ignored data and normalization isolation
│       │   ├── ScoreExplanationTests.cs
│       │   ├── TrainingExampleTests.cs
│       │   ├── TrainingInvariantsTests.cs    # Effective data, independent validation and coordinate-preserving warm starts
│       │   ├── RankingMetricsTests.cs
│       │   ├── PerUserRankingMetricsTests.cs        # Per-user macro averaging: equal weight per user regardless of library size
│       │   ├── ScoringAblationEvalTests.cs          # Offline ablation eval: synthetic taste-driven population, NDCG@10 with vs without genre-engagement + SeriesAffinity across Heuristic / Heuristic+Learned / full Ensemble tiers
│       │   ├── ScoringGoldenLockTests.cs            # Behavior-lock test: pins deterministic digest of Heuristic+Learned+Neural scoring output
│       │   ├── GenreEvidencePenaltyTests.cs          # Missing-genre neutrality, observed mismatch penalties, explanations and v6 snapshots
│       │   └── ScoringParityTests.cs                # 41-feature parity pins: Score vs explanation agreement, weight-sum range, enum count
│       ├── WatchHistory/          # Watch history service tests
│       │   ├── LanguageAffinityTests.cs
│       │   ├── PlaybackLanguageEvidenceTests.cs       # Saved-index provenance, missing/empty availability and detached copies
│       │   ├── WatchHistoryServiceLanguageProfileTests.cs # Language-profile aggregation from watch history; NormalizeLanguage rows
│       │   ├── UserWatchProfileTests.cs        # Cache invalidation for lazy props, case-insensitive dictionary re-assignment (guards case-sensitive cache-deserialisation from silently regressing genre/language matching), null-safe setters, TopPeople boundaries (min-count filter, tie-break, cap at 20)
│       │   ├── WatchHistoryCompatTests.cs      # IUserManager API compatibility (MissingMethodException handling)
│       │   ├── WatchHistoryServiceExcludedLibraryTests.cs # Excluded libraries drop items from profile-building queries; pass-through when none excluded
│       │   └── WatchHistoryServiceTests.cs
│       ├── RecommendationCacheServiceTests.cs
│       ├── RecommendationCacheServiceErrorHandlingTests.cs # Save/load IO failures degrade gracefully under an exclusive lock (cross-platform)
│       ├── RecommendationCacheServiceExtendedTests.cs  # Defensive branches missed by RecommendationCacheServiceTests: null-argument guard, directory auto-creation when DataPath does not exist, load of a file containing literal "null"
│       ├── RecommendationDtoTests.cs
│       ├── RecommendationEngineTests.cs
│       └── RecommendedItemTests.cs                     # Setter null-coalescing on the RecommendedItem DTO: SEVEN collection properties (Genres, PeopleNames, Studios, Tags, AudioLanguages, SubtitleLanguages, BoxSetIds) MUST swallow a null assignment and expose an empty list instead. Cache round-trips through JsonSerializer can null any of them; downstream training/scoring code iterates with foreach without null-guards. Reassignment (non-null → null) must actively replace the backing field so a re-clear doesn't leak the previous list.
└── TestFixtures/                  # Shared test helpers
    ├── ControlledWaitTimeProvider.cs # Explicit test deadline control; cancellation cases cannot race the production two-second timeout
    ├── RecommendationPrecisionScenarios.cs # Shared synthetic inputs for real-engine acceptance and source-identical before/after evaluation
    ├── EngineTestFactory.cs       # Centralised builder for a fully-mocked recommendation Engine (7 constructor dependencies wired to sensible empty-collection defaults + a strategy override hook). Returns an EngineHarness record bundling the engine with all Moq references so tests can override a single collaborator without re-wiring the other six; keeps the Engine-tests suite resilient to future constructor-signature changes (one-line fix here vs. shotgun surgery across N test files)
    ├── DirectoryLinkTestHelper.cs # Creates directory symlinks or Windows junctions for filesystem tests without requiring elevated symlink privileges
    └── PluginSingletonLifecycleTests.cs  # Verifies Plugin.Instance singleton lifecycle (InitializePluginInstance, TeardownPluginInstance, ResetPluginConfiguration): null/non-null state transitions, idempotency, and fresh-config guarantee after teardown+reinit
```

### Test Guidelines

- Use `Moq` for mocking Jellyfin interfaces
- Test both happy path and edge cases
- Scheduled task tests should verify all three modes: Activate, DryRun, Deactivate
- Backup tests should cover round-trip (create → serialize → deserialize → restore)
- Recommendation tests should verify scoring determinism and feature vector consistency

#### Plugin singleton isolation

Several controllers and services read `Plugin.Instance` directly. Tests that need the singleton must manage its lifecycle explicitly:

```csharp
// In constructor / test setup:
ControllerTestFactory.InitializePluginInstance();
ControllerTestFactory.ResetPluginConfiguration(); // start from known defaults

// In Dispose() / teardown:
ControllerTestFactory.TeardownPluginInstance();   // null the static field so the next class starts clean
```

- Always call `TeardownPluginInstance()` in `IDisposable.Dispose()`, not just `ResetPluginConfiguration()`.  
  `Reset` only overwrites the config object; the next test class that calls `Initialize` will silently skip re-init (the guard `if (Plugin.Instance != null) return`) and inherit whatever state the previous class left behind.
- Tests that mutate `Plugin.Instance.Configuration` must be placed in the `[Collection("ConfigOverride")]` collection so xUnit serialises them and prevents cross-class races.
- Never depend on `Plugin.Instance` being non-null in a test that does not call `InitializePluginInstance()`. The singleton is not set up by the xUnit runner.

## Architecture Overview

### Project Structure

```text
Jellyfin.Plugin.JellyfinHelper/
├── BuildTasks/
│   └── ComposeConfigPage.cs     # MSBuild task for config page composition
├── i18n/                        # Internationalization files (en, de, fr, es, pt, sv, zh, tr)
├── Plugin.cs                    # Entry point, web page registration, script injection
├── PluginServiceRegistrator.cs  # DI registration for all services
├── MediaExtensions.cs           # Extension methods for media analysis
├── js/
│   ├── discovery-sidebar.js     # Discovery sidebar + tab registration (embedded resource, injected into index.html)
│   └── native-tabs.js           # Self-contained Home tab registry (JellyfinHelperTabs)
│   └── client-lifecycle.js      # Shared authentication and navigation signals
├── Api/
│   ├── ArrIntegrationController.cs      # Radarr/Sonarr integration API
│   ├── BackupController.cs              # Backup/restore API
│   ├── CleanupStatisticsController.cs   # Cleanup statistics API
│   ├── ConfigurationController.cs       # Plugin configuration API
│   ├── ConfigurationResponse.cs         # Read-only masked projection of PluginConfiguration returned by GET /Configuration - all API key fields replaced with a fixed-length mask sentinel (ApiKeyMask); empty string when no key is stored. Static factory method FromConfig(PluginConfiguration) keeps the mapping in one place.
│   ├── MaskedArrInstanceConfig.cs       # Arr-instance view model used inside ConfigurationResponse (Name, Url, masked ApiKey). Separate from ArrInstanceConfig so the real key never appears in the serialized GET response.
│   ├── ApiKeyMaskResolver.cs            # Shared logic for the ApiKeyMask sentinel: IsMask(candidate) + ResolveArrKey(incoming, url, name, stored). Used by the save path (ConfigurationController) AND the stateless Test-Connection endpoints (ArrIntegrationController/SeerrController) so a masked key echoed back is resolved to the real stored key server-side and the mask is never forwarded upstream. Unresolvable mask → empty string (caller must not test).
│   ├── DiscoveryController.cs           # Seerr Discovery API - admin (all users, services, requests)
│   ├── TraktOfficialPluginController.cs # Admin-only GET /JellyfinHelper/Trakt/OfficialPluginStatus: reports whether the official Trakt plugin is present (shares the route prefix with TraktController; each admin Trakt concern has exactly one controller)
│   ├── SimklOfficialPluginController.cs # Admin-only GET /JellyfinHelper/Simkl/OfficialPluginStatus: reports whether the official SIMKL plugin is present
│   ├── UserDiscoveryController.cs       # Seerr Discovery API - user-facing (own results, requests)
│   ├── DiscoverySupport.cs              # Shared helpers for both discovery controllers: GetCurrentUserId(ClaimsPrincipal) claim resolution and BuildExcludedItemKeys(store, userId, onError) union of dismissed+requested items. onError is a callback so each controller keeps its own static log template (CA2254).
│   ├── DiscoveryRequestDto.cs           # Request submission DTO (TmdbId, MediaType, overrides)
│   ├── DiscoveryDismissDto.cs           # Dismiss request DTO (TmdbId, MediaType)
│   ├── DiscoveryImpressionsDto.cs       # Bounded visible-card identifiers; ownership and features are recovered from server-issued deliveries
│   ├── TraktDiscoveryResponse.cs        # Trakt personal envelope (Linked flag + DiscoveryResult)
│   ├── SimklDiscoveryResponse.cs        # SIMKL personal envelope: Linked, state, history revision and optional DiscoveryResult
│   ├── OfficialTraktPluginStatusResponse.cs # Admin-only GET /Trakt/OfficialPluginStatus payload: Present flag so the config page can relax the own-client-id requirement
│   ├── OfficialSimklPluginStatusResponse.cs # Admin-only GET /Simkl/OfficialPluginStatus payload: Present flag
│   ├── FolderBrowserController.cs       # Folder browser API (server-side directory listing)
│   ├── RequestResult.cs                 # Generic success/failure response model
│   ├── GrowthTimelineController.cs      # Library growth timeline API
│   ├── LibraryInsightsController.cs     # Library insights API
│   ├── LogsController.cs               # Plugin logs API
│   ├── MediaStatisticsController.cs     # Media statistics API
│   ├── ModelBindingLogFilter.cs        # IAsyncActionFilter (Order = int.MinValue) attached to endpoints via [ServiceFilter]. Surfaces model-binding failures (invalid field types, null request body) into IPluginLogService BEFORE [ApiController]'s auto-400 short-circuits the request - without this filter, the auto-400 makes it out but no plugin-log entry is written, leaving admins with a bare HTTP 400 and no server-side trace to debug against. Registered as Scoped in PluginServiceRegistrator; do NOT register globally (would rewrite responses of other Jellyfin controllers that have their own error contracts).
│   ├── PingController.cs               # /JellyfinHelper/Ping liveness endpoint - no dependencies, returns { ok, plugin, version }. The Settings save flow probes this after a failed save to distinguish "backend unreachable" (Ping also fails) from "backend reachable, request rejected" (Ping succeeds). Uses the same [Authorize(RequiresElevation)] policy as the other admin endpoints so a successful ping proves the entire auth + routing + reverse-proxy chain is intact for admins.
│   ├── RecommendationController.cs      # ML recommendations API
│   ├── RecommendationPlaylistRecoveryController.cs # Administrator-only ambiguous creation recovery
│   ├── SeerrController.cs              # Jellyseerr/Overseerr integration API
│   ├── TranslationsController.cs        # i18n translations API
│   ├── TrashController.cs               # Trash bin API
│   ├── ConfigurationSaveResponse.cs     # PUT /Configuration response: message + warnings list
│   ├── ConnectionTestResponse.cs        # Arr/Seerr connection-test response: success flag + message
│   ├── EnsembleDiagnosticsResponse.cs   # Read-only stored/effective user mix, coefficients, quality/maturity, and personal/global scope
│   ├── MetadataDiagnosticsController.cs # Admin-only read of bounded source/cache/runtime health; no fetch, fit, history write or cleanup
│   ├── MetadataDiagnosticsResponse.cs  # Versioned health, scoped-observation coverage and 41-coordinate imputation response
│   ├── MetadataRuntimeState.cs         # Runtime pressure, resident models and bounded workers
│   ├── MetadataProviderState.cs        # Shared HTTP response ownership, queue and deferrals
│   ├── MetadataProviderScope.cs        # Credential-free hashed provider/app cooldown scope
│   ├── MetadataProviderCounters.cs     # HTTP outcomes, explicitly separate from metadata completeness
│   ├── MetadataTitleCacheState.cs      # Provider/config/language entry and byte admission state
│   ├── MetadataCacheActivity.cs        # Projected lookup hits/misses and last persistence result
│   ├── MetadataTitleCacheLimits.cs     # Declared title observation count and byte budgets
│   ├── MetadataTraktCacheState.cs      # Bounded process-local personal/trending/backoff/fetch state
│   ├── MetadataDetailCacheState.cs     # Byte-bounded raw details and shared acquisitions
│   ├── MetadataObservationField.cs     # Known/empty, stale-fallback and expired fields per scoped observation
│   ├── MetadataFeatureFrame.cs         # Last successful selection inputs, not historical precision or catalog completeness
│   ├── MetadataFeatureCount.cs         # Raw versus model-imputed coordinate counts, including dependent interactions
│   ├── FolderBrowserResponse.cs         # GET /Configuration/LibraryPaths response: list of LibraryPathEntry
│   ├── LibraryEntry.cs                  # Library name + collectionType entry (used in LibraryListResponse)
│   ├── LibraryListResponse.cs           # GET /Configuration/Libraries response: list of LibraryEntry
│   ├── LibraryPathEntry.cs              # Library name + filesystem path entry (used in FolderBrowserResponse)
│   ├── LogLevelResponse.cs              # PUT /Configuration/LogLevel response: message + active log level
│   ├── CodecCardOrderUpdateRequest.cs   # PUT /Configuration/CodecCardOrder request: desired card id order
│   ├── CodecCardOrderResponse.cs        # PUT /Configuration/CodecCardOrder response: message + stored normalized order
│   ├── PingResponse.cs                  # GET /Ping response: ok flag, plugin name, version string
│   ├── SeerrUrlResponse.cs              # GET /UserDiscovery/ExternalLinks response: Seerr base URL
│   ├── TraktDiscoveryResponse.cs        # GET /Discovery/My/Trakt envelope: Linked flag + optional scored Result
│   ├── TrashAccessEntry.cs              # Per-path access result entry (used in TrashAccessResponse)
│   ├── TrashAccessResponse.cs           # POST /Trash/CheckAccess response: allAccessible flag + results
│   ├── TrashConfigResponse.cs           # GET /Trash/Contents response: useTrash, retentionDays, libraries
│   ├── TrashDeleteResponse.cs           # DELETE /Trash/Folders response: deleted + failed counts
│   ├── TrashFoldersResponse.cs          # GET /Trash/Folders and POST /Trash/FoldersForPath response: paths + isAbsolute
│   ├── TrashLibraryInfo.cs              # Per-library trash info entry (used in TrashConfigResponse)
│   ├── TrashPathQueryRequest.cs         # DTO for querying trash folders at a specific path
│   ├── TrashRelocateRequest.cs          # DTO for relocating trash between paths
│   ├── TrashRelocateResponse.cs         # POST /Trash/Relocate response: moved + failed counts
│   ├── TrashSizeResponse.cs             # GET /Trash/Summary response: totalSize + totalItems
│   └── UserActivityController.cs        # User activity insights API
├── Configuration/
│   ├── PluginConfiguration.cs   # All config properties with defaults
│   ├── ClampReportEntry.cs      # Record for reporting clamped config values at startup
│   ├── TaskMode.cs              # Deactivate / DryRun / Activate enum
│   ├── CodecCardCatalog.cs      # Canonical Codecs-tab card ids + shared order normalization (dedupe, drop unknown, append missing)
│   └── ArrInstanceConfig.cs     # Per-instance Arr configuration
├── Services/
│   ├── Activity/                    # User watch activity tracking
│   │   ├── IUserActivityInsightsService.cs
│   │   ├── UserActivityInsightsService.cs
│   │   ├── IUserActivityCacheService.cs
│   │   ├── UserActivityCacheService.cs
│   │   ├── UserActivityResult.cs
│   │   ├── UserActivitySummary.cs
│   │   └── UserItemActivity.cs
│   ├── Backup/
│   │   ├── BackupData.cs              # Backup data model - `ContainsSecrets` flag (true when any API key is included in the export) so callers can warn the user before download
│   │   ├── BackupRestoreSummary.cs    # Restore outcome DTO - `CredentialsChanged` flag (true when any API key was overwritten with a different value from the backup); set by RestoreConfiguration alongside a WARN log entry
│   │   ├── BackupService.cs           # Create/restore backup
│   │   ├── BackupValidator.cs         # Comprehensive input validation
│   │   └── BackupSanitizer.cs         # Clamp/normalize values
│   ├── Common/                      # Shared cross-service helpers
│   │   ├── AtomicFile.cs            # Atomic text-file write (temp+move) with bounded retry on transient AV/indexer sharing violations
│   │   ├── LanguageIdentity.cs      # Shared language identity/aliases and strict language-only thematic exclusion
│   │   ├── BatchFallbackHelper.cs   # try-batch/fall-back-per-item wrapper (Jellyfin 12+ batch APIs)
│   │   ├── ExceptionExtensions.cs   # IsFatal() catch-filter: OOM + StackOverflow must never be swallowed
│   │   ├── HttpResponseReader.cs    # Size-bounded provider bodies; ARR catalogs retain the 100-MiB compatibility allowance with streaming/full-population pressure admission
│   │   ├── ResourceBudget.cs        # Runtime pressure admission without truncation, forced GC or historical-data deletion
│   │   ├── RuntimeMemoryPressureException.cs # Typed confirmed-pressure deferral; unexpected admission errors retain their original cause
│   │   ├── ResourceUsage.cs         # Runtime/container memory and processor measurements
│   │   ├── RuntimeResourceSampler.cs # Fresh host/current-cgroup/ancestor pressure with independent heap allowance; bounded GC fallback without forced collections
│   │   ├── ProviderRequestCoordinator.cs # Bounded shared provider/app cooldown, queue and response-lifetime admission
│   │   ├── ProviderUri.cs # Configured HTTP base directories retain URI rather than host filesystem separators
│   │   ├── ProviderResilienceHandler.cs # Full-response deadlines, body-completion backoff streaks and caller/timeout separation; no unsafe mutation replay
│   │   ├── ProviderDeferredException.cs # Typed capacity/cooldown deferral preserving retry deadlines
│   │   ├── PluginDataLifecycle.cs   # Uninstall-only write close/drain; normal operation retains histories
│   │   ├── PluginDataManifest.cs    # Exact owned legacy/current/fallback/configuration artifacts and link-safe boundaries
│   │   ├── PluginDataCleaner.cs     # Uninstall-only exact-file and empty-directory cleanup; no broad recursive deletes
│   │   ├── LimitedStream.cs         # Read-only Stream wrapper that throws ResponseTooLargeException past a byte cap (EOF probe at exact limit)
│   │   ├── ResponseTooLargeException.cs # Typed exception thrown by HttpResponseReader when a body exceeds the size limit
│   │   ├── SsrfGuard.cs             # Shared SSRF guard: blocks cloud metadata hosts on every Arr/Seerr outbound path (controller + config-save)
│   │   └── ReparsePointGuard.cs    # Shared fail-closed primitives for reparse-point detection and safe link-node deletion (used by cleanup tasks + TrashService)
│   ├── FolderBrowser/               # Server-side folder browsing
│   │   ├── IFolderBrowserService.cs # Interface for folder listing
│   │   ├── FolderBrowserService.cs  # Implementation: lists directories with safety guards
│   │   ├── FolderBrowseResult.cs    # Browse result container (entries + current path)
│   │   └── FolderEntry.cs           # Single folder/file entry DTO
│   ├── Recommendation/              # ML recommendation system
│   │   ├── Engine/                  # Core recommendation logic
│   │   │   ├── RecommendationEngine.cs # Orchestrator: profiles → candidates → scoring → results
│   │   │   ├── TrainingService.cs   # Implicit feedback training pipeline
│   │   │   ├── Training/            # Training sub-components (refactored from TrainingService)
│   │   │   │   ├── TrainingDataBuilder.cs      # Builds labeled training examples from watch history
│   │   │   │   ├── RecommendationChoiceBuilder.cs # Available-before-recommendation choice capture and held-out-safe contrasts
│   │   │   │   ├── RecommendationChoiceHistory.cs # Bounded observed-choice replay across playlist generations with original timestamps and permanent folds
│   │   │   │   ├── TrainingFeatureComputer.cs  # Computes feature vectors for training candidates
│   │   │   │   ├── TrainingHistory.cs          # Conservative dated playback; later/undated favorites and ratings never become historical preferences
│   │   │   │   ├── TrainingHistoryCache.cs     # Build-owned playback copies and bounded cutoff reuse; target exclusions never modify shared snapshots
│   │   │   │   ├── TrainingHistoryIndex.cs     # First-playback indexes and immutable exact-cutoff views; arbitrary query order never replays all user histories
│   │   │   │   ├── TrainingNeighbourTimeline.cs # Per-target neighbour overlap/difference indexes, retained only for the currently trained user's neighbourhood
│   │   │   │   ├── DiscoveryFeedbackExampleBuilder.cs # Phase 4: training from discovery interactions
│   │   │   │   └── LibraryItemMetadata.cs       # Live-library item→(studios/tags/BoxSet ids) map threaded into training for serve parity
│   │   │   ├── PreferenceBuilder.cs # Genre/studio/tag/people preference extraction
│   │   │   ├── DiversityReranker.cs # MMR diversity and exploration within available evidenced interests
│   │   │   ├── MediaTypeBalance.cs # Soft per-user movie/series selection targets from completed material, without altering model features or scores
│   │   │   ├── MovieSequencePolicy.cs # Explicit provider-identified movie dependencies with eligible predecessor substitution and deduplicated backfill
│   │   │   ├── GenreNormalizer.cs # i18n/provider genre identities and aliases, including broad semantic keyword classification
│   │   │   ├── CollectionMembershipResolver.cs # Linked BoxSets with scoped fallback and unresolved-member sequence guards
│   │   │   ├── CollectionContinuationCatalog.cs # Detached confirmed movie release sequences; no cached user outcomes
│   │   │   ├── TemporalFeatures.cs  # Day-of-week/hour-of-day affinity computation
│   │   │   ├── ReasonResolver.cs    # Human-readable recommendation explanations
│   │   │   ├── ReasonAnchorContext.cs # Concrete anchors (collection/country/writer/tag/era) for reasons
│   │   │   ├── SimilarityComputer.cs # Genre/people/tag similarity
│   │   │   ├── CollaborativeFilter.cs # Jaccard + IDF co-occurrence
│   │   │   ├── ContentAffinityResolver.cs # Shared library-free resolvers for content-affinity source data
│   │   │   ├── ContentScoring.cs    # Recency, rating, engagement scoring
│   │   │   ├── ContentFitProfile.cs # Title-balanced semantic keywords; weak audience hints, not rating bans
│   │   │   ├── TitleInterestEvidence.cs # Independent positive title strength with original playback dates and explicit opinions
│   │   │   ├── ProducerPreferenceProfile.cs # Qualified company affinity weighted by independent titles and content context
│   │   │   ├── ContentDescriptor.cs # Evidence-based content families, independent of language and parental permission
│   │   │   ├── TitleMetadataSnapshot.cs # Immutable metadata, dated native alias bridges and lean per-source numeric witnesses for historical replay
│   │   │   ├── MetadataSourceScope.cs # Captured provider scope; credentials are hashed for cache persistence
│   │   │   ├── SupplementaryTitleMetadataService.cs # Optional scheduled ARR catalog metadata acquisition
│   │   │   ├── TitleMetadataMerger.cs # Scoped freshness/replacement, independent-source provenance and conflict-safe projections
│   │   │   ├── TitleProviderIdentity.cs # Typed TVDB/IMDb aliases from the same Jellyfin item
│   │   │   ├── ProviderKeyword.cs # Immutable keyword ID/label pairs for language-independent story matching
│   │   │   ├── ProviderStudioReference.cs # Provider/kind/ID entities; producer identity is independent of broadcaster names
│   │   │   ├── ProducerEvidence.cs # Shared current/historical producer keys, unknown/empty semantics and legacy isolation
│   │   │   ├── TitleMetadataCache.cs # Shared bounded provider-scoped metadata; scheduled refresh and persistence only
│   │   │   ├── MetadataCoverage.cs # Two process-local selection frames; raw/model-imputed coordinates and explicit legacy classification
│   │   │   └── EngineConstants.cs   # Shared constants (thresholds, windows)
│   │   ├── Scoring/                 # Pluggable scoring strategies
│   │   │   ├── IScoringStrategy.cs   # Also declares ITrainableStrategy (no separate file)
│   │   │   ├── IStrategySelector.cs
│   │   │   ├── IPerUserEnsembleRegistry.cs   # Per-user ensemble registry contract (per-user models + global fallback)
│   │   │   ├── PerUserEnsembleRegistry.cs    # One mixture per user; immutable global Cold Start priors and personal Warm Start fitting
│   │   │   ├── ResidentModelCapacityException.cs # Isolated personal-model admission deferral; read-side shared scoring keeps complete user batches available
│   │   │   ├── EnsembleBlendBounds.cs        # Groups the per-user blend bounds (alpha min/max, genre-penalty floor) into one config-resolved value
│   │   │   ├── HeuristicScoringStrategy.cs  # Fixed weights (rule-based)
│   │   │   ├── LearnedScoringStrategy.cs    # Adaptive ML (SGD linear)
│   │   │   ├── NeuralScoringStrategy.cs     # MLP with Adam optimizer
│   │   │   ├── NeuralScoringStrategy.TrainingState.cs # Atomic continuing optimizer checkpoints and coordinate-covariant clamps
│   │   │   ├── NeuralTrainingState.cs       # Validated detached moments, clock and input-coordinate limits
│   │   │   ├── ModelInputFeatures.cs        # Shared v6 thematic inputs, names and fitting-only imputation
│   │   │   ├── EnsembleScoringStrategy.cs   # Blends heuristic + learned + neural
│   │   │   ├── EnsembleScoringStrategy.Validation.cs # Detached fitting, independent mixture approval and atomic scope-bound promotion
│   │   │   ├── EnsembleDiagnostics.cs        # Immutable live state; effective shares use scoring's frozen/offset rules without changing model state
│   │   │   ├── AdmissionMixture.cs           # Nonnegative coefficients with absolute ML/Neural budgets and existing blend order
│   │   │   ├── AdmissionScores.cs            # Coherent precomputed component predictions
│   │   │   ├── AdmissionModels.cs            # Frozen model candidates and actual incumbent reference
│   │   │   ├── AdmissionDecision.cs          # Assessment without model mutation or persistence
│   │   │   ├── ProvisionalServingAssessment.cs # Separate target/attempt/retained calibration losses, never acceptance utility
│   │   │   ├── AdmissionEvidence.cs          # Unique effective calibration/acceptance support
│   │   │   ├── AdmissionUtility.cs           # Nullable ranking/calibration and paired improvement evidence
│   │   │   ├── RecommendationChoiceEvidence.cs # Detached chronological choice query, not binary rejection evidence
│   │   │   ├── RecommendationChoiceAlternative.cs # Stable identity and copied original inputs of an available alternative
│   │   │   ├── AcceptedModelBundle.cs        # One complete accepted v6 parameter/mix/evidence version
│   │   │   ├── AcceptedModelStore.cs         # Atomic checkpoint; working models remain intact on rejection or failure
│   │   │   ├── SupersededModelSchema.cs       # Validation-only discarded-schema receipts; no old predictor loading or conversion
│   │   │   ├── AcceptanceObservationLedger.cs # Single checksummed exact spent-title set, separate from bounded model archives
│   │   │   ├── AcceptedPrediction.cs         # Pinned component/mix version; configuration caps never create a minimum-alpha cliff
│   │   │   ├── ModelTrainingAssessment.cs    # Attempt/retirement receipts and unique maturity; never grants model trust or stamps trained weights
│   │   │   ├── EnsembleAdmissionEvaluator.cs # Separate calibration/acceptance, paired utility screens, macro-user ranking and incumbent comparisons
│   │   │   ├── ChoiceRankingAdmissionEvaluator.cs # Independent available-title choice ranking, separate from binary outcome validation
│   │   │   ├── OperatingMixturePolicy.cs      # Shared maturity/ramp and bounded calibration-only operational correction
│   │   │   ├── StrategySelector.cs          # A/B testing: deterministic user→strategy routing
│   │   │   ├── NeuralFeatureImportance.cs   # Permutation-based feature importance for MLP
│   │   │   ├── CandidateFeatures.cs         # Shared 41-feature vector with FeatureIndex enum
│   │   │   ├── LanguageFeatureImputation.cs  # Fitting-only observed language means; nullable legacy-compatible availability flags
│   │   │   ├── DefaultWeights.cs            # Centralized default weights
│   │   │   ├── ScoringHelper.cs             # Shared scoring utilities
│   │   │   ├── ScoreExplanation.cs          # Per-feature score breakdown
│   │   │   ├── TrainingExample.cs           # Training data container
│   │   │   ├── TrainingMath.cs              # Shared eligibility, held-out MSE and input-layer rebasing
│   │   │   └── RankingMetrics.cs            # P@K, R@K, NDCG@K evaluation
│   │   ├── WatchHistory/            # User watch profile building
│   │   │   ├── IWatchHistoryService.cs
│   │   │   ├── WatchHistoryService.cs
│   │   │   ├── UserWatchProfile.cs
│   │   │   ├── LanguageProfileEntry.cs
│   │   │   ├── PlaybackLanguageEvidence.cs   # Single-pass availability capture and conservative saved selections
│   │   │   └── WatchedItemInfo.cs              # Detached playback, local/provider genre provenance and conservative metadata cutoffs
│   │   ├── Playlist/                # Recommendation → Jellyfin playlist sync
│   │   │   ├── IRecommendationPlaylistService.cs
│   │   │   ├── RecommendationPlaylistService.cs
│   │   │   ├── PlaylistLibraryServices.cs # Shared current library configuration and virtual-media detector for delivery
│   │   │   ├── HostedPlaylistInventory.cs # Host-side owner-filtered playlist IDs without viewer visibility
│   │   │   ├── PlaylistOwnerOperations.cs # Bounded per-owner creation, recovery and cleanup leases
│   │   │   ├── PlaylistCreationJournal.cs # Durable pre-create ownership inventory and marking state
│   │   │   ├── PlaylistExposureHistory.cs # Publication-only repeat utility, bounded history and durable recovery
│   │   │   ├── PlaylistPredictionCodec.cs # Storage-only compaction of dated prediction evidence within unchanged publication budgets
│   │   │   ├── PlaylistPublicationChecksum.cs # Process/host-independent receipt digests and exact legacy prediction witnesses
│   │   │   ├── PlaylistPublicationProof.cs # Original owner/attempt/publication membership, never current manual additions
│   │   │   └── PlaylistSyncResult.cs
│   │   ├── IRecommendationEngine.cs
│   │   ├── IRecommendationCacheService.cs
│   │   ├── RecommendationCacheService.cs
│   │   ├── CandidateRankingDiagnostics.cs     # Bounded initial-ranking metadata, not training evidence
│   │   ├── CandidateRankingEntry.cs           # Captured score/order and selection stage
│   │   ├── RecommendedItem.cs
│   │   └── RecommendationResult.cs
│   ├── Arr/                     # Radarr/Sonarr integration
│   ├── Cleanup/                 # File cleanup services
│   │   ├── ITrashService.cs            # Trash bin interface (move, purge, relocate, access check)
│   │   ├── TrashService.cs             # Trash bin implementation
│   │   ├── TrashItemInfo.cs            # Trash item metadata DTO
│   │   ├── TrashPathAccessResult.cs    # Permission check result (read/write/exists)
│   │   ├── ICleanupConfigHelper.cs     # Cleanup configuration interface
│   │   ├── CleanupConfigHelper.cs      # Library filtering, trash path resolution
│   │   ├── ICleanupTrackingService.cs  # Cleanup statistics tracking interface
│   │   └── CleanupTrackingService.cs   # Persists bytes-freed/items-deleted counters
│   ├── ConfigAccess/            # Plugin configuration access
│   ├── Link/                    # .strm/symlink repair
│   ├── PluginLog/               # Structured plugin logging
│   ├── WebInjection/            # Request-time script injection (no external plugin)
│   │   ├── DiscoveryScriptTag.cs     # Shared script tag builder + removal regex (single source of truth)
│   │   ├── IndexHtmlTransformer.cs   # Pure index.html transform: idempotent insert + version-independent removal
│   │   ├── ScriptInjectionStartupFilter.cs # ASP.NET middleware that injects the tag into GET /web responses
│   ├── Security/                # Secrets at rest (Data Protection)
│   │   ├── ISecretProtector.cs      # Protect/Unprotect/IsProtected contract; DP:: prefix marks ciphertext so legacy plaintext is read as-is and lazily re-encrypted on next save
│   │   └── SecretProtector.cs       # Data Protection impl: DataPath keyring (not machine bound), idempotent Protect, fail-closed Unprotect on undecryptable blobs
│   ├── Seerr/                   # Jellyseerr/Overseerr integration
│   │   ├── ISeerrIntegrationService.cs   # Seerr cleanup (request removal)
│   │   ├── SeerrIntegrationService.cs
│   │   └── Discovery/               # Seerr Discovery (external recommendations)
│   │       ├── ISeerrDiscoveryService.cs
│   │       ├── SeerrDiscoveryService.cs  # Orchestrator: profiles → TMDb query → scoring → results
│   │       ├── SeerrDiscoveryCoreServices.cs # Typed transport and current watch/library services
│   │       ├── SeerrDiscoveryModelServices.cs # Typed model, cache and feedback services
│   │       ├── SeerrDiscoveryRuntimeServices.cs # Typed logging, secrets and virtual-item services
│   │       ├── SeerrDiscoveryOptionalServices.cs # Optional ratings, server, memberships and title metadata
│   │       ├── SeerrRequestResult.cs     # Explicit submitted/already-requested intent outcome
│   │       ├── SeerrRequestCoordinator.cs # Per-title async coordination, independent cancellation and idle-lock disposal
│   │       ├── SeerrTitleStatus.cs       # Status-only detail parsing, separate from scoring enrichment and certification
│   │       ├── DiscoveryCacheService.cs  # Disk/memory snapshots; one managed writer and bounded cancellation-aware scheduled saves
│   │       ├── ExternalCandidateFeatureBuilder.cs  # Builds the shared 41-feature vector for TMDb items
│   │       ├── DiscoverySelection.cs                # Personal relevance floor, genre diversity and collection saturation
│   │       ├── PersonalDiscoveryRetrieval.cs        # Provider-title seeds replace variety slots; fair optional frontier without score bonuses
│   │       ├── NullableDateTimeConverter.cs  # Graceful DateTime? JSON deserialization (handles empty strings from TMDb)
│   │       ├── ParentalRatingHelper.cs   # Child-safe content filtering
│   │       ├── CertificationResolver.cs   # Actual Seerr movie/TV certifications resolved through Jellyfin's own country-aware rating mapper
│   │       ├── TmdbGenreMap.cs           # Jellyfin ↔ TMDb genre ID mapping
│   │       ├── TmdbDiscoverItem.cs       # TMDb candidate DTO
│   │       ├── TmdbDiscoverResponse.cs   # TMDb API page response
│   │       ├── DiscoveryResult.cs        # Per-user result container
│   │       ├── DiscoveryRecommendation.cs # Single recommendation DTO
│   │       ├── ExternalDiscoveryCandidate.cs # Public candidate shape fed to ScoreExternalCandidatesAsync by the Trakt source (tmdbId/mediaType/genres/rating/poster/sourceRank)
│   │       ├── SeerrUser.cs             # Seerr user model (with JellyfinUserId mapping + Permissions)
│   │       ├── SeerrUserPage.cs         # Paginated user list response
│   │       ├── SeerrPermissions.cs      # [Flags] enum of all Overseerr/Jellyseerr permission bits
│   │       ├── SeerrPermissionExtensions.cs # Permission evaluation (HasPermission, CanRequest, CanSelectQualityProfile)
│   │       ├── UserRequestPermissionResult.cs # Permission check result (CanRequest + allowed profiles)
│   │       ├── AllowedQualityProfile.cs # Single quality profile the user may select
│   │       ├── SeerrServiceInfo.cs      # Radarr/Sonarr service config from Seerr
│   │       ├── SeerrQualityProfile.cs   # Quality profile DTO
│   │       ├── SeerrRootFolder.cs       # Root folder DTO
│   │       ├── SeerrCredits.cs          # TMDb credits response (cast + crew)
│   │       ├── SeerrCastMember.cs       # Cast member DTO
│   │       ├── SeerrCrewMember.cs       # Crew member DTO
│   │       ├── SeerrMediaDetailResponse.cs # Detailed media info from Seerr
│   │       ├── IDiscoveryFeedbackStore.cs  # Training feedback persistence interface
│   │       ├── DiscoveryDismissalIdentityStore.cs # Independent bounded permanent dismissal identities and atomic per-user publication
│   │       ├── DiscoveryFeedbackStore.cs   # File-based feedback store (shown/dismissed/requested/watched)
│   │       ├── DiscoveryFeedbackRecoveryJournal.cs # Bounded durable server-owned original feedback evidence
│   │       ├── DiscoveryFeedbackEntry.cs   # Per-item interaction tracking model
│   │       ├── DiscoveryFeedbackResult.cs  # Per-user feedback container
│   │       ├── DiscoveryDismissedItem.cs    # Permanent typed dismissal identity, separate from bounded fitting history
│   │       └── DiscoveryInteractionStatus.cs # Enum: Shown/Dismissed/Requested/RequestedAndWatched
│   ├── Statistics/              # Media statistics
│   │   ├── MediaStatisticsUserDataSource.cs # Local enabled-user and batch-first watch-data boundary; scan caches remain caller-owned
│   │   ├── IArrOrphanProtectionService.cs # Optional scan-local Arr ownership contract
│   │   ├── ArrOrphanProtectionService.cs # Bounded configured-only ownership lookup through the existing Arr integration
│   │   └── OrphanProtectionSnapshot.cs # Immutable positive ownership and scoped uncertainty; no deletion authorization
│   └── Timeline/                # Library growth tracking
│       ├── IGrowthTimelineService.cs   # Interface for timeline generation
│       ├── GrowthTimelineService.cs    # Orchestrator: scans library directories, builds incremental entries, writes result JSON
│       ├── TimelineAggregator.cs       # Pure stateless aggregation: DetermineGranularity (daily/weekly/monthly/yearly by span), GenerateBucketStarts, BuildIncrementalEntries, ConsolidateToGranularity (display projection), IsDayBased, MergeDailySeries - all internal static, no I/O. Storage is always daily; coarser levels are a client-side zoom projection.
│       ├── GrowthTimelineBaseline.cs   # Baseline snapshot DTO (first-scan directory sizes + timestamps)
│       ├── BaselineDirectoryEntry.cs   # Single directory entry in the baseline
│       ├── GrowthTimelineResult.cs     # Timeline result DTO (buckets + granularity label)
│       ├── GrowthTimelinePoint.cs      # Single data point in the timeline (date + size + count)
│       ├── ILibraryInsightsService.cs  # Interface for library insights aggregation
│       ├── LibraryInsightsService.cs   # Aggregates growth data into per-library insights
│       ├── LibraryInsightsResult.cs    # Insights result DTO
│       └── LibraryInsightEntry.cs      # Per-library insight entry
│   ├── Simkl/                   # SIMKL discovery source (official Jellyfin SIMKL plugin, read-only)
│   │   ├── SimklApi.cs              # SIMKL API and CDN base URLs (env-overridable for e2e) and request identity
│   │   ├── SimklModels.cs           # SIMKL response types and the tolerant mapping of its JSON
│   │   ├── SimklRateLimitHandler.cs # Reads a 429 body: a rate_limit burst waits one second, daily limits keep Retry-After
│   │   ├── ISimklApiClient.cs       # Read-only SIMKL API contract
│   │   ├── SimklApiClient.cs        # All SIMKL HTTP calls; API calls run one at a time, tokens only to the API host
│   │   ├── SimklHistory.cs          # Saved per-user history records and the store contract
│   │   ├── SimklHistoryStore.cs     # One JSON file per user, cached in memory; answers the watched-title lookup
│   │   ├── ISimklHistorySyncService.cs # Background history sync contract and the per-user state it reports
│   │   ├── SimklHistorySyncService.cs # Full import once, then changes only; one sync per user, waits, account checks and missing-id lookups
│   │   ├── ISimklWatchedTitles.cs   # Watched-title lookup contract for Discovery filtering
│   │   ├── SimklWatchedSet.cs       # Watched ids of one user (TMDb, IMDb, TVDB)
│   │   ├── SimklSuggestionBuilder.cs # Picks liked titles as seeds, scores and merges their suggestions, interleaves lists
│   │   ├── SimklMapper.cs           # Maps SIMKL titles onto discovery candidates; anime movies carry the IMDb id Seerr must confirm
│   │   ├── ISimklDiscoveryService.cs # Personal and trending list contract
│   │   ├── SimklDiscoveryService.cs # Builds both lists in the background, one build per user and list; in-memory caches only
│   │   └── External/                # Coupling to the OFFICIAL Jellyfin SIMKL plugin, confined to one place
│   │       ├── IOfficialSimklPluginReader.cs # Presence probe + read-only per-user login lookup contract
│   │       ├── OfficialSimklPluginReader.cs  # Reads Jellyfin.Plugin.Simkl.xml with a hardened XmlReader; classifies the login; never refreshes or writes
│   │       └── SimklLogin.cs                 # Login state + token snapshot; ToString omits the token
│   ├── Trakt/                   # Trakt discovery source (official Jellyfin Trakt plugin, read-only)
│   │   ├── TraktApi.cs              # Shared Trakt API base URL (env-overridable for e2e, defaults to api.trakt.tv)
│   │   ├── ITraktDiscoveryService.cs # Personal (official-plugin token) + global trending (official client id) contract; both scored through the shared seam
│   │   ├── TraktDiscoveryService.cs # Fetch personal + trending, map to candidates, score via ScoreExternalCandidatesAsync, per-user + global cache, RefreshAll warms linked users
│   │   ├── ITraktPersonalSourceService.cs # Per-user source-lifecycle contract (official-token resolve, cheap link check, warm ids)
│   │   ├── TraktPersonalSourceService.cs  # Resolves the official plugin token as read-only source; owns all resolution rules so the discovery service stays within its constructor budget
│   │   ├── TraktPersonalSource.cs         # Resolved source value (official client id + bearer)
│   │   ├── TraktMapper.cs           # Typed candidates, stable source ranks and matching observation scopes/acquisition times for shared publication
│   │   ├── TraktCacheService.cs     # In-memory per-user personal + global trending cache with TTL + invalidation
│   │   ├── TraktIds.cs              # Cross-service id bag (trakt/slug/tmdb); items without tmdb are dropped on mapping
│   │   ├── TraktMediaItem.cs        # A Trakt movie/show (title/year/overview/rating/certification/genres/ids)
│   │   ├── TraktTrendingItem.cs     # Trending wrapper (watchers + nested movie or show)
│   │   └── External/                # Coupling to the OFFICIAL Jellyfin Trakt plugin, confined to one place
│   │       ├── IOfficialTraktPluginReader.cs # Presence probe + read-only per-user token lookup contract
│   │       ├── OfficialTraktPluginReader.cs  # Reads <PluginConfigurationsPath>/Trakt.xml with a hardened XmlReader (no DTD/XXE, size-capped, namespace-agnostic, whitespace-packing-safe); TryGetToken matches on LinkedMbUserId, GetLinkedUserIds enumerates all usable users (for pre-warming); honors the foreign LOCAL-time expiry; strictly read-only (never refreshes/writes back); fails closed
│   │       ├── OfficialTraktToken.cs          # Helper-owned read-only token snapshot (access token + expiry; no refresh token held); never references the foreign assembly
│   │       └── OfficialTraktPluginGuids.cs    # The foreign plugin id (4fe3201e-…) + config file name (Trakt.xml); central foreign-schema constants
├── ScheduledTasks/
│   ├── HelperCleanupTask.cs         # Main orchestrator task
│   ├── HelperCleanupHostServices.cs # Host library, filesystem, logging and statistics services
│   ├── HelperCleanupExecutionServices.cs # Cleanup execution, configuration and credential services
│   ├── HelperCleanupActivityServices.cs # Observed activity services
│   ├── HelperCleanupRecommendationServices.cs # Recommendation, playlist and Discovery services
│   ├── CleanTrickplayTask.cs
│   ├── CleanEmptyMediaFoldersTask.cs
│   ├── CleanOrphanedSubtitlesTask.cs
│   ├── RepairLinksTask.cs            # Repairs broken .strm/symlink references
│   ├── RecommendationsTask.cs        # ML recommendation generation sub-task
│   └── UserActivityUpdateTask.cs     # User activity aggregation sub-task
└── PluginPages/
    ├── configPage.template.html # HTML shell (build-time composition)
    ├── configPage.html          # Generated output (do not edit)
    ├── css/                     # Per-tab CSS modules
    │   ├── Shared.css, Overview.css, Codecs.css, Health.css
    │   ├── Trends.css, Settings.css, ArrIntegration.css, Logs.css
    │   └── Recommendations.css  # Discover tab styles
    └── js/                      # Per-tab JS modules + eslint.config.js
        ├── Shared.js, Overview.js, Codecs.js, Health.js
        ├── Trends.js, Settings.js, ArrIntegration.js, Logs.js
        ├── Recommendations.js    # Discover tab logic
        ├── FolderBrowser.js      # Folder browser UI (path picker for settings)
        └── Main.js               # Tab routing, IIFE close
```

### Complete File Index

The trees above are a curated, commented overview. **This index is the authoritative,
complete listing** of every tracked source and test file (`.cs` / `.html` / `.css` /
`.js`) in the two projects, enforced by the `ContributingDocCoverageTests` drift
guard, which fails the build if any tracked file is missing here. Generated build
artifacts (`bin/`, `obj/`) and the composed `PluginPages/configPage.html` (git-ignored)
are intentionally excluded. When you add a file, add a line for it here.

`Jellyfin.Plugin.JellyfinHelper/`

- `MediaExtensions.cs`
- `Plugin.cs`
- `PluginServiceRegistrator.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/`

- `MediaExtensionsTests.cs` - Tests MediaExtensions video/subtitle/image/audio/nfo sets, codec map, and language codes
- `ContributingDocCoverageTests.cs` - Drift guard: every tracked source/test file must be listed in this index
- `PluginServiceRegistratorTests.cs`
- `InsecureNamedClientTlsTests.cs` - Live TLS proof: insecure named clients complete a handshake with an untrusted loopback cert while strict clients reject it
- `PluginTests.cs`
- `PluginResolveRealPathTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/Api/`

- `ArrIntegrationControllerExtendedTests.cs`
- `ArrIntegrationControllerTests.cs`
- `ApiKeyMaskResolverTests.cs` - Tests the ApiKeyMask sentinel resolver (IsMask + ResolveArrKey: passthrough, Name+URL / URL-only matching, duplicate-name collisions, no-match, null-guard)
- `BackupControllerExtendedTests.cs`
- `BackupControllerTests.cs`
- `CleanupStatisticsControllerTests.cs` - Tests CleanupStatisticsController returns cleanup stats payload (bytes freed, items, timestamp)
- `ConfigurationControllerTests.cs`
- `ConfigurationRequestValidatorTests.cs` - Tests ConfigurationRequestValidator: age/retention bounds, Arr/Seerr rules, trash-path traversal guards
- `ConfigurationResponseTests.cs`
- `DiscoveryControllerExtendedTests.cs`
- `DiscoveryControllerTests.cs`
- `DiscoverySupportTests.cs` - Tests DiscoverySupport GetCurrentUserId claim resolution and BuildExcludedItemKeys feedback/dismiss union
- `FolderBrowserControllerTests.cs`
- `GrowthTimelineControllerTests.cs` - Tests GrowthTimelineController computed/cached timeline and 429 refresh rate-limiting
- `LibraryInsightsControllerTests.cs` - Tests LibraryInsightsController compute-and-cache behavior and recompute on cache expiry
- `LogsControllerTests.cs` - Tests LogsController get/download/clear logs and min-level/source input validation
- `MediaStatisticsControllerTests.cs` - Tests MediaStatisticsController scan, cache persistence, and latest-result retrieval
- `ModelBindingLogFilterTests.cs`
- `PingControllerTests.cs`
- `RecommendationControllerTests.cs`
- `RecommendationControllerDiagnosticsTests.cs`
- `ResponseDtoTests.cs`
- `SeerrControllerTests.cs` - Tests SeerrController TestConnection input validation and success/failure/timeout responses
- `TraktOfficialPluginControllerTests.cs` - Tests TraktOfficialPluginController OfficialPluginStatus mirrors the reader's presence probe
- `SimklOfficialPluginControllerTests.cs` - Tests SimklOfficialPluginController status and its admin-only route
- `TranslationsControllerTests.cs` - Tests TranslationsController language lookup, config-default fallback, and lang-code validation
- `TraktDiscoveryDtoTests.cs` - Tests Trakt discovery DTOs (linked/unlinked envelope, JSON round-trips)
- `TrashControllerTests.cs`
- `UserActivityControllerTests.cs`
- `UserDiscoveryControllerAccessEnabledTests.cs`
- `UserDiscoveryControllerSubmitTests.cs`
- `UserDiscoveryControllerSimklTests.cs`
- `UserDiscoveryControllerTraktTests.cs`
- `UserDiscoveryControllerTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/Configuration/`

- `PluginConfigurationSerializationTests.cs`
- `TaskModeTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/PluginPages/`

- `ArrIntegrationHtmlTests.cs`
- `CodecsHtmlTests.cs`
- `ConfigPageHtmlTests.cs`
- `ConfigPageTemplateTests.cs`
- `ConfigPageTestBase.cs`
- `DiscoverHtmlTests.cs`
- `FolderBrowserHtmlTests.cs`
- `HealthHtmlTests.cs`
- `LogsHtmlTests.cs`
- `MainHtmlTests.cs`
- `OverviewHtmlTests.cs`
- `RecommendationsHtmlTests.cs`
- `SettingsHtmlTests.cs`
- `SharedHtmlTests.cs`
- `TrendsHtmlTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/ScheduledTasks/`

- `CleanEmptyMediaFoldersTaskTests.cs` - Tests CleanEmptyMediaFoldersTask orphan detection, placeholder/library-type skips (incl. Book/eBook libraries which must never be scanned or deleted), and byte accounting
- `CleanupTaskReparseGuardTests.cs` - Tests cleanup tasks skip reparse-point/symlink directories to prevent traversal outside libraries
- `CleanOrphanedSubtitlesTaskProcessLocationTests.cs`
- `CleanOrphanedSubtitlesTaskTests.cs` - Tests CleanOrphanedSubtitlesTask base-name parsing and BCP-47 language/flag suffix stripping
- `CleanTrickplayTaskTests.cs` - Tests CleanTrickplayTask orphaned .trickplay folder detection, media-match keeps, and error handling
- `CleanTrickplayTrashExclusionTests.cs`
- `CleanTrickplayTraversalRegressionTests.cs` - Tests real deletion and trash moves without follow-up warnings, exact Overview API counters and idempotence, dry-run/failed-move safety, and eager/deferred scan-error isolation
- `CleanupSafetyRegressionTests.cs` - Tests cancellation before removal, deferred enumeration isolation, confirmed-action accounting on abort, zero-byte subtitle moves and vanished subtitle sources
- `HelperTaskProgressTests.cs` - Final-completion ownership, stale/nonfinite callbacks, bounded coalescing, observer failures and concurrent monotonic reporting
- `TaskPersistenceRegressionTests.cs` - Confirmed cache-write outcomes and preservation of existing playlists after persistence failure
- `HelperCleanupTaskTests.cs` - Tests HelperCleanupTask orchestration: sub-task activate/dry-run/skip, Seerr, progress, trash purge
- `ServiceDependencyGroupTests.cs` - Required cleanup and Discovery groups fail before member access; logger categories remain owned by the consumer
- `RecommendationsTaskTests.cs`
- `RepairLinksTaskTests.cs`
- `UserActivityUpdateTaskTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/`

- `DateTimeNormalizationTests.cs`
- `FileSystemHelperTests.cs` - Tests FileSystemHelper directory-size calc and dictionary count/accumulate/path helpers
- `I18nServiceTests.cs` - Tests I18nService translations, config-page key sync, and Lazy load concurrency
- `PathValidatorTests.cs` - Tests PathValidator safe-path, filename sanitization, and sensitive-system-path checks
- `VirtualItemDetectorTests.cs` - Tests virtual-flag/empty-path/plugins-path detection with sibling-boundary and platform-casing guards, and that a real library under the data directory stays owned
- `LibraryUserAccessTests.cs` - Checks host tag initialization and preserves current library scope before attaching bounded IDs

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Activity/`

- `UserActivityCacheServiceTests.cs` - Tests JSON cache save/load round-trip, corruption recovery, and directory auto-creation
- `UserActivityDtoTests.cs` - Tests activity DTO defaults, UTC normalization, and reference-equality semantics
- `UserActivityInsightsServiceTests.cs` - Tests activity report building, completion math, and batch user-data fallback contract

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Arr/`

- `ArrComparisonResultTests.cs` - Tests ArrComparisonResult collection defaults, item addition, and ordering
- `ArrIntegrationServiceTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Backup/`

- `BackupSanitizerTests.cs`
- `BackupServicePerformanceTests.cs`
- `BackupServiceRestoreConfigTests.cs`
- `BackupServiceTests.cs`
- `BackupValidatorTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Cleanup/`

- `CleanupConfigHelperTests.cs` - Tests cleanup config helpers: task modes, trash-path resolution, library filtering (incl. IsCleanupEligibleCollectionType excluding books/music/boxsets), age guards
- `CleanupTrackingServiceTests.cs` - Tests cleanup statistics recording and accumulation when Plugin.Instance is null
- `TrashControllerAccessTests.cs`
- `TrashControllerRelocateTests.cs`
- `TrashControllerSecurityTests.cs` - Security tests: TrashController rejects unsafe delete paths outside libraries
- `TrashServiceAccessTests.cs`
- `TrashServiceGuardTests.cs`
- `TrashServiceInternalHelpersTests.cs`
- `TrashServicePathAccessTests.cs` - Permission-denied branches: existing-dir-not-writable and non-existent-path-parent-not-writable in CheckPathAccess, plus unreadable-folder enumeration catch in GetTrashSummary/GetTrashContents (real OS denial with root-bypass probe)
- `TrashServicePathLengthTests.cs`
- `TrashServiceRelocateTests.cs`
- `TrashServiceReparseAndRaceTests.cs` - Tests TrashService reparse-point guard and concurrent-move race safety
- `TrashServiceSecurityTests.cs` - Security tests: TrashService resists path traversal, null bytes, and malicious names
- `TrashServiceTests.cs` - Tests trash move (including explicit success for empty directories), timestamp parsing, retention purge, and contents/summary listing

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Common/`

- `AtomicFileTests.cs`
- `BatchFallbackHelperTests.cs`
- `ExceptionExtensionsTests.cs`
- `LanguageIdentityTests.cs` - Tests canonical code resolution, display names, and tag cleaning

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/ConfigAccess/`

- `PluginConfigurationServiceTests.cs` - Tests PluginConfigurationService via fake accessor: init state, version, get/save config

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/WebInjection/`

- `DiscoveryScriptTagTests.cs`
- `IndexHtmlTransformerTests.cs`
- `ScriptInjectionStartupFilterTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/FolderBrowser/`

- `FolderBrowserDtoTests.cs`
- `FolderBrowserServiceTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Link/`

- `LinkRepairEnumerationRegressionTests.cs` - Partial candidate enumeration cannot authorize a unique link repair

- `LinkRepairPerformanceTests.cs` - Performance tests for LinkRepairService on large .strm/symlink/mixed directory trees
- `LinkRepairSecurityTests.cs` - Security tests: path traversal, injection, oversized/null-byte link content stay safe
- `LinkRepairServiceTests.cs` - Unit tests for LinkRepairService find/process/repair logic across strm and symlink handlers
- `StrmLinkHandlerTests.cs` - Unit tests for StrmLinkHandler CanHandle, ReadTarget, and WriteTarget behavior
- `SymlinkHandlerTests.cs` - Unit tests for SymlinkHandler including atomic temp-then-replace WriteTarget path
- `SymlinkHelperTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/PluginLog/`

- `PluginLogEntryTests.cs` - Unit tests for PluginLogEntry model defaults, init properties, and edge cases
- `PluginLogServiceTests.cs` - Unit tests for PluginLogService logging, level filtering, ring buffer, and export

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Recommendation/`

- `RecommendationCacheServiceExtendedTests.cs`
- `RecommendationCacheServiceTests.cs`
- `RecommendationDtoTests.cs`
- `RecommendationEngineTests.cs`
- `RecommendedItemTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Recommendation/Engine/`

- `RecommendationTaskEngineTests.cs` - Read-only batch counter invariants, failed observers and intermediate completed-user generation progress

- `CollaborativeFilterTests.cs`
- `ContentScoringTests.cs`
- `DiversityRerankerTests.cs`
- `EngineBoxSetLookupTests.cs`
- `EngineBoxSetTests.cs`
- `EngineCommunityPopularityTests.cs`
- `EngineEpisodicWatchHistoryTests.cs`
- `EngineExceedsMaxRatingTests.cs`
- `EngineFullPipelineTests.cs`
- `EngineHelperTests.cs`
- `EngineInstanceTests.cs`
- `EngineLanguageAffinityTests.cs`
- `EngineLibraryMetadataTests.cs`
- `GenreExposureRampTests.cs`
- `PreferenceBuilderTests.cs`
- `ReasonResolverTests.cs`
- `SimilarityComputerTests.cs`
- `TemporalFeaturesTests.cs`
- `TrainingServiceTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Recommendation/Engine/Training/`

- `CollectionProgressionBoostTests.cs`
- `TrainingDataBuilderTests.cs`
- `PerUserTrainingDataBuilderTests.cs`
- `TrainingDataBuilderMetadataParityTests.cs`
- `TrainingFeatureComputerTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Recommendation/Playlist/`

- `PlaylistExposureHistoryTests.cs`
- `PlaylistPublicationChecksumTests.cs`
- `PlaylistPredictionCodecTests.cs`
- `RecommendationPlaylistServiceTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Recommendation/Scoring/`

- `EnsembleScoringStrategyAdvancedTests.cs`
- `EnsembleDiagnosticsTests.cs`
- `NeuralFeatureImportanceTests.cs`
- `NeuralScoringStrategyTests.cs`
- `RankingMetricsTests.cs`
- `PerUserRankingMetricsTests.cs`
- `PerUserEnsembleRegistryTests.cs`
- `EnsembleBlendBoundsTests.cs`
- `PerUserGoldenDigestTests.cs`
- `LearnedScoringStrategySeedTests.cs`
- `ScoreExplanationTests.cs`
- `ScoringAblationEvalTests.cs`
- `ScoringParityTests.cs`
- `ScoringStrategyTests.cs`
- `StrategySelectorTests.cs`
- `TrainingExampleTests.cs`
- `TrainingInvariantsTests.cs` - Regression cases for ignored/expired batches, effective ensemble counts, authoritative held-out validation, loaded-model quality, Adam continuity and coordinate-preserving dense-layer rebasing

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Recommendation/WatchHistory/`

- `LanguageAffinityTests.cs`
- `UserWatchProfileTests.cs`
- `WatchHistoryCompatTests.cs`
- `WatchHistoryServiceTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Seerr/`

- `SeerrIntegrationServiceTests.cs`
- `SeerrMediaDetailsTests.cs`
- `SeerrRequestPageTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Seerr/Discovery/`

- `DiscoveryCacheServiceTests.cs`
- `DiscoveryDismissalIdentityStoreTests.cs`
- `DiscoveryFeedbackStoreTests.cs`
- `DiscoveryRecommendationTests.cs`
- `DiscoveryRegressionTests.cs`
- `ExternalCandidateFeatureBuilderExtendedTests.cs`
- `ExternalCandidateFeatureBuilderTests.cs`
- `ExternalCandidateFeatureImputationTests.cs`
- `NullableDateTimeConverterTests.cs`
- `ParentalRatingHelperTests.cs`
- `SeerrDiscoveryDtoTests.cs`
- `SeerrDiscoveryGenerationTests.cs`
- `SeerrDiscoveryServiceCacheStampedeTests.cs` - Concurrency tests for SeerrDiscoveryService user-cache stampede correctness
- `SeerrDiscoveryServiceCacheTests.cs` - Tests for SeerrDiscoveryService TTL user cache: warm/cold hits and non-caching of failures
- `SeerrDiscoveryServiceHelperTests.cs`
- `SeerrDiscoveryServiceHttpTests.cs`
- `SeerrDiscoveryServiceReasonTests.cs`
- `SeerrDiscoveryServiceTests.cs`
- `SeerrDiscoveryServiceUserResolutionTests.cs`
- `SeerrPermissionExtensionsTests.cs`
- `TmdbDiscoverItemTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Statistics/`

- `MediaStatisticsResultTests.cs` - Unit tests for MediaStatisticsResult aggregate totals and dictionary rollups
- `MediaStatisticsResultLanguageTests.cs` - Unit tests for MediaStatisticsResult audio/subtitle language and watched aggregates
- `MediaStatisticsServiceTests.cs` - Unit tests for MediaStatisticsService library scanning and statistics calculation
- `MediaStatisticsServiceOrphanTests.cs` - Recursive audio/video, registered media, placeholders, exclusions, incomplete scans and optional Arr protection
- `ArrOrphanProtectionServiceTests.cs` - Configured-only requests, multi-instance isolation, root mappings, TLS/key handling and cancellation
- `OrphanProtectionSnapshotTests.cs` - Ancestor/descendant protection without sibling matches, scoped uncertainty and path normalization
- `MediaStatisticsServiceTvShowTests.cs` - Unit tests for MediaStatisticsService TV show structure and orphaned-metadata handling
- `MediaStatisticsServiceBitrateTests.cs` - Unit tests for MediaStatisticsService bitrate tier thresholds and legacy mapping
- `MediaStatisticsServiceLanguageTests.cs` - Unit tests for MediaStatisticsService audio/subtitle language extraction
- `MediaStatisticsServiceWatchedTests.cs` - Unit tests for MediaStatisticsService watched status extraction (disabled users excluded)
- `MediaStatisticsUserDataSourceTests.cs` - Local user availability, disabled accounts, batch/per-item fallback and cancellation
- `WatchedUserDetailTests.cs` - Unit tests for the WatchedUserDetail DTO defaults and JSON round-trip
- `StatisticsCacheServiceTests.cs` - Unit tests for StatisticsCacheService persisting and loading cached statistics results

`Jellyfin.Plugin.JellyfinHelper.Tests/Services/Timeline/`

- `GrowthTimelineModelTests.cs` - Unit tests for growth timeline models and their JSON serialization
- `GrowthTimelinePerformanceTests.cs` - Performance tests for TimelineAggregator cumulative-timeline computation on large datasets
- `GrowthTimelineServiceTests.cs` - Unit tests for GrowthTimelineService building growth timelines from library files
- `GrowthTimelineSymlinkTests.cs`
- `LibraryInsightsResultTests.cs`
- `LibraryInsightsServiceTests.cs` - Unit tests for LibraryInsightsService change-type classification and insights logic
- `TimelineAggregatorTests.cs`

`Jellyfin.Plugin.JellyfinHelper.Tests/TestFixtures/`

- `CleanupTaskTestBase.cs` - Base class for cleanup task tests providing mocked config/tracking/trash and log helpers
- `ConfigOverrideCollection.cs` - xUnit collection definition serializing tests that mutate shared plugin configuration
- `ControllerTestFactory.cs` - Factory building API controllers and plugin instances with mocked dependencies for tests
- `DirectoryLinkTestHelper.cs` - Creates directory symlinks or Windows junctions for filesystem tests without requiring elevated symlink privileges
- `EngineTestFactory.cs`
- `PluginSingletonLifecycleTests.cs`
- `TestDataGenerator.cs` - Central generator for test data objects like VirtualFolderInfo and LibraryStatistics
- `FixtureFactoryTests.cs` - Library factory null/default/custom-location contracts and controller JSON-body setup validation, UTF-8 length, and cancellation overrides
- `TestMockFactory.cs` - Central factory for commonly used mocks and PluginLogService instances across tests

`Jellyfin.Plugin.JellyfinHelper/Api/`

- `ArrIntegrationController.cs`
- `ApiKeyMaskResolver.cs` - Shared ApiKeyMask sentinel logic (IsMask + ResolveArrKey) used by the save path and the Test-Connection endpoints so a masked key is resolved to the real stored key server-side and never forwarded upstream
- `ArrTestConnectionRequest.cs` - Request DTO carrying URL, API key, and optional Name for testing a Radarr/Sonarr connection (Name disambiguates the stored key when the API key is the masked sentinel)
- `BackupController.cs`
- `CleanupStatisticsController.cs`
- `ConfigurationController.cs`
- `ConfigurationRequestValidator.cs` - Validates config-update fields: ranges, Arr instances, Seerr URL, trash path safety
- `ConfigurationResponse.cs`
- `ConfigurationSaveResponse.cs`
- `ConfigurationUpdateRequest.cs` - Request DTO for updating the full plugin configuration via the API
- `ConnectionTestResponse.cs`
- `EnsembleDiagnosticsResponse.cs`
- `DiscoveryController.cs`
- `DiscoveryDismissDto.cs`
- `DiscoveryRequestDto.cs`
- `DiscoverySupport.cs` - Shared GetCurrentUserId + BuildExcludedItemKeys helpers for the two discovery controllers
- `FolderBrowserController.cs`
- `FolderBrowserResponse.cs`
- `GrowthTimelineController.cs`
- `LibraryEntry.cs`
- `LibraryInsightsController.cs`
- `LibraryListResponse.cs`
- `LibraryPathEntry.cs`
- `LogLevelResponse.cs`
- `LogLevelUpdateRequest.cs` - Request DTO for updating only the plugin log level via PUT /Configuration/LogLevel
- `LogsController.cs`
- `MaskedArrInstanceConfig.cs`
- `MediaStatisticsController.cs`
- `ModelBindingLogFilter.cs`
- `PingController.cs`
- `PingResponse.cs`
- `RecommendationController.cs`
- `RecommendationPlaylistRecoveryController.cs`
- `RequestResult.cs`
- `SeerrController.cs`
- `SeerrTestRequest.cs` - Request DTO carrying URL and API key for testing a Seerr connection
- `TraktOfficialPluginController.cs` - Admin-only GET OfficialPluginStatus under the same route prefix; reports official-plugin presence
- `SimklOfficialPluginController.cs` - Admin-only GET OfficialPluginStatus for the official SIMKL plugin
- `OfficialSimklPluginStatusResponse.cs`
- `SeerrUrlResponse.cs`
- `TranslationsController.cs`
- `TrashAccessEntry.cs`
- `TrashAccessResponse.cs`
- `TrashConfigResponse.cs`
- `TrashController.cs`
- `TrashDeleteResponse.cs`
- `TrashFoldersResponse.cs`
- `TrashLibraryInfo.cs`
- `TrashPathQueryRequest.cs`
- `TrashRelocateRequest.cs`
- `TrashRelocateResponse.cs`
- `TrashSizeResponse.cs`
- `UserActivityController.cs`
- `UserDiscoveryController.cs`

`Jellyfin.Plugin.JellyfinHelper/BuildTasks/`

- `ComposeConfigPage.cs`

`Jellyfin.Plugin.JellyfinHelper/Configuration/`

- `ArrInstanceConfig.cs`
- `ClampReportEntry.cs`
- `PluginConfiguration.cs`
- `TaskMode.cs`

`Jellyfin.Plugin.JellyfinHelper/PluginPages/`

- `configPage.template.html`

`Jellyfin.Plugin.JellyfinHelper/PluginPages/css/`

- `ArrIntegration.css`
- `Codecs.css`
- `Health.css`
- `Logs.css`
- `Overview.css`
- `Recommendations.css`
- `Settings.css`
- `Shared.css`
- `Trends.css`

`Jellyfin.Plugin.JellyfinHelper/PluginPages/js/`

  - `ArrIntegration.js`
  - `Codecs.js`
  - `CodecsExplorer.js`
  - `FolderBrowser.js`
  - `Health.js`
  - `Logs.js`
- `Main.js`
- `Overview.js`
- `Recommendations.js`
- `Settings.js`
- `Shared.js`
- `UiPrimitives.js` - Shared dialog focus, keyboard tabs, scoped UI tokens, card removal, and toast lifetimes. Embedded in both the dashboard and the Discovery script response.
- `Trends.js`

The authored `docs/index.html` loader also loads `UiPrimitives.js` before
Discovery and includes it in the dashboard module list. Its guarded IIFE keeps
both views on one UI runtime; generated assets are still copied by the pipeline.

Panel transitions use measured presentation heights and the native Web Animations
API: larger sections settle in 200 ms, smaller disclosures and custom dropdowns
in 160 ms, and Codec/Health detail panels in 180 ms. The Discovery poster flip
uses a calmer 280 ms ease-in-out. Closing content becomes inert immediately and
receives `hidden` after the transition. Reversals cancel the previous completion,
asynchronous content retargets within the original time budget, and reduced motion
stays immediate.
Initial rendering and bulk tree actions do not animate. Native select menus keep
their browser behavior. Losing a Discovery prerequisite closes its setup hint
immediately, cancels pending motion and resets the accessibility state so the
first click after reenabling Discovery opens it again.

`JellyfinHelperUi.showToast(message, options)` accepts omitted, null or partial
options without mutating the caller's object. Missing or null fields default to
the shared `jfh-toast` styles, a 5000 ms lifetime and the close label `Close`.
Explicit zero durations remain immediate; localized labels and custom classes
are preserved. Custom classes supply their own `-visible` and `-hidden` styles.
Default toasts are pointer-accessible, support light/dark and reduced motion,
and do not require Discovery styles.

Closing an Explorer filter removes only its popover after motion completes.
It must not rebuild results: tree expansion and file details remain usable
while the editor closes, including after Escape.

`Jellyfin.Plugin.JellyfinHelper/ScheduledTasks/`

- `BaseLibraryCleanupTask.cs` - Abstract Template Method base for library cleanup tasks: iterate locations, delete, log, record
- `CleanEmptyMediaFoldersTask.cs`
- `CleanOrphanedSubtitlesTask.cs`
- `CleanTrickplayTask.cs`
- `HelperCleanupTask.cs`
- `HelperTaskProgress.cs` - Bounded, monotonic, thread-safe phase reporting; only the orchestrator confirms final completion
- `RecommendationsTask.cs`
- `RepairLinksTask.cs`
- `UserActivityUpdateTask.cs`

`Jellyfin.Plugin.JellyfinHelper/Services/`

- `DateTimeNormalization.cs` - Shared UTC DateTime normalization helpers for DTOs
- `FileSystemHelper.cs` - Best-effort filesystem helpers: directory sizing and dictionary accumulation
- `I18nService.cs` - i18n translation loader from embedded JSON resources with caching
- `JsonDefaults.cs` - Shared JSON serializer options (camelCase, indented, case-insensitive)
- `LibraryPathResolver.cs` - Resolves and deduplicates library folder paths from the library manager; `IsUnderAllowedRoot` tests whether an item path sits under an allowed library root (directory-boundary aware, platform-cased), and `GetLibraryRootScope`/`IsAllowed` extend this so an excluded library nested under an allowed one is denied by the most specific matching root
- `LibraryRootScope.cs` - Carries the allowed and excluded library roots resolved for a recommendation run so `LibraryPathResolver.IsAllowed` can deny nested exclusions
- `LibraryUserAccess.cs` - Delegates per-user visibility to Jellyfin's configured access queries for history, cached recommendations and playlist delivery
- `PathValidator.cs` - Path validation guarding traversal, sensitive system roots, and safe deletion
- `PathComparison.cs` - Single source of truth for OS-appropriate file-system path comparison (StringComparison/StringComparer); macOS folds case, Linux is ordinal
- `TmdbLibraryMapper.cs` - Maps library items to `(TmdbId, MediaType)` tuples; shared by the recommendation engine and Seerr discovery so "already in library" uses one implementation
- `VirtualItemDetector.cs` - Flags virtual stub library entries (virtual flag, empty path, or a path inside the host plugins directory where external helpers like JellyNext write their stubs) so they do not count as owned content and suppress discovery suggestions; a real library under the data directory but outside plugins stays owned

`Jellyfin.Plugin.JellyfinHelper/Services/Activity/`

- `IUserActivityCacheService.cs`
- `IUserActivityInsightsService.cs`
- `UserActivityCacheService.cs`
- `UserActivityInsightsService.cs`
- `UserActivityResult.cs`
- `UserActivitySummary.cs`
- `UserItemActivity.cs`

`Jellyfin.Plugin.JellyfinHelper/Services/Arr/`

- `ArrComparisonResult.cs` - Result of comparing an Arr app with Jellyfin: InBoth, InArrOnly, InArrOnlyMissing, InJellyfinOnly
- `ArrIntegrationService.cs` - Radarr/Sonarr API client: test connection, fetch movies/series, compare against Jellyfin folders
- `ArrMovie.cs` - DTO representing a Radarr movie (title, year, IMDb/TMDb ID, HasFile, path)
- `ArrSeries.cs` - DTO representing a Sonarr series (title, year, IDs, path, episode file/total counts)
- `IArrIntegrationService.cs` - Interface for the Radarr/Sonarr integration service (connection test, fetch movies/series)

`Jellyfin.Plugin.JellyfinHelper/Services/Backup/`

- `BackupArrInstance.cs` - Plain DTO for an Arr instance in backup data (name, url, apiKey) for safe deserialization
- `BackupData.cs`
- `BackupRestoreSummary.cs`
- `BackupSanitizer.cs`
- `BackupService.cs`
- `BackupValidationResult.cs` - Result of validating a backup payload: Errors, Warnings, and IsValid flag
- `BackupValidator.cs`
- `IBackupService.cs` - Interface for creating and restoring plugin backups (oversize check, create, restore)

`Jellyfin.Plugin.JellyfinHelper/Services/Cleanup/`

- `CleanupConfigHelper.cs`
- `CleanupTrackingService.cs`
- `ICleanupConfigHelper.cs`
- `ICleanupTrackingService.cs`
- `ITrashService.cs` - Cleanup callers use `MoveToTrashWithResult` to distinguish a successful zero-byte move from failure; `MoveToTrash` retains its legacy byte-count contract
- `TrashItemInfo.cs`
- `TrashPathAccessResult.cs`
- `TrashService.cs`

`Jellyfin.Plugin.JellyfinHelper/Services/Common/`

- `AtomicFile.cs`
- `BatchFallbackHelper.cs`
- `ExceptionExtensions.cs`
- `ICachePersistence.cs` - Optional confirmed cache-write contract; legacy best-effort cache APIs remain compatible
- `LanguageIdentity.cs` - Shared media language identity: track tags to canonical ISO 639-1 codes and stable English display names (codes, endonyms, UI locale exonyms, diacritic folding)
- `TaskWorkProgress.cs` - Observer failures never change training, scoring or persistence decisions

`Jellyfin.Plugin.JellyfinHelper/Services/ConfigAccess/`

- `IPluginConfigurationService.cs` - Testable abstraction for reading/mutating/saving plugin configuration
- `PluginConfigurationService.cs` - Config service backed by Plugin.Instance with lock-guarded read-mutate-save

`Jellyfin.Plugin.JellyfinHelper/Services/WebInjection/`

- `DiscoveryScriptTag.cs`
- `IndexHtmlTransformer.cs`
- `ScriptInjectionStartupFilter.cs`

`Jellyfin.Plugin.JellyfinHelper/Services/FolderBrowser/`

- `FolderBrowseResult.cs`
- `FolderBrowserService.cs`
- `FolderEntry.cs`
- `IFolderBrowserService.cs`

`Jellyfin.Plugin.JellyfinHelper/Services/Link/`

- `ILinkHandler.cs` - Strategy interface for reading/writing a single link type (.strm, symlink)
- `ILinkRepairService.cs` - Interface for scanning libraries and repairing broken link references
- `ISymlinkHelper.cs` - Abstraction over symlink filesystem ops to enable testing without real symlinks
- `LinkFileResult.cs` - Result model for a single inspected link file (paths and status)
- `LinkFileStatus.cs` - Enum of link inspection outcomes: Valid, Repaired, Broken, Ambiguous, InvalidContent
- `LinkRepairResult.cs` - Aggregate result of a repair run with per-status counts over file results
- `LinkRepairService.cs` - Scans libraries, validates link targets, and repairs broken links via handlers
- `StrmLinkHandler.cs` - Link handler reading/writing .strm text files (supports URL targets)
- `SymlinkHandler.cs` - Link handler for symlinks; rewrites atomically via temp-link plus replace
- `SymlinkHelper.cs` - Production ISymlinkHelper using real File APIs; detects links via reparse+LinkTarget

`Jellyfin.Plugin.JellyfinHelper/Services/PluginLog/`

- `IPluginLogService.cs` - Interface for the in-memory ring-buffer plugin log service with dual-logging support
- `PluginLogEntry.cs` - Model for a single plugin log entry (timestamp, level, source, message, exception)
- `PluginLogService.cs` - Thread-safe ring-buffer plugin log service with dual-logging, filtering, and text export

`Jellyfin.Plugin.JellyfinHelper/Services/Recommendation/`

- `IRecommendationCacheService.cs`
- `IRecommendationEngine.cs`
- `IRecommendationTaskEngine.cs` - Optional task-only progress and read-only generation without changing legacy engine calls
- `RecommendationCacheService.cs`
- `RecommendationResult.cs`
- `RecommendedItem.cs`

`Jellyfin.Plugin.JellyfinHelper/Services/Recommendation/Engine/`

- `CollaborativeFilter.cs`
- `ContentAffinityResolver.cs`
- `CountryIdentity.cs` - Canonical country facts and per-title deduplication without inferring countries from locations
- `CreditField.cs`
- `CreditIdentityIndex.cs`
- `CreditMetadataCapture.cs`
- `CreditMetadataSnapshot.cs`
- `CreditPreferenceProfile.cs`
- `PersonCredit.cs`
- `ProviderPersonIdentity.cs`
- `ContentScoring.cs`
- `DiversityReranker.cs`
- `RecommendationEngine.cs` - Public orchestrator implementing the stable recommendation interfaces; its concrete type, logger and interface contracts are covered by `Services/Recommendation/Engine/EngineInstanceTests.cs` alongside the existing engine pipeline tests. The concrete type and its generic logger category replace `Engine`; external direct consumers must update. Its single public constructor now accepts named, fully typed library (history/manager/relationships/metadata), scoring (strategy/selector/registry) and feedback (configuration/store) tuple groups plus the direct plugin log and `ILogger<RecommendationEngine>`; this authorized concrete-constructor ABI change leaves namespaces, interfaces and HTTP contracts unchanged.
- `EngineConstants.cs`
- `PreferenceBuilder.cs`
- `ReasonResolver.cs`
- `SimilarityComputer.cs`
- `TemporalFeatures.cs`
- `TrainingService.cs`

`Jellyfin.Plugin.JellyfinHelper/Services/Recommendation/Engine/Training/`

- `DiscoveryFeedbackExampleBuilder.cs`
- `LibraryItemMetadata.cs`
- `TrainingDataBuilder.cs`
- `TrainingFeatureComputer.cs`

`Jellyfin.Plugin.JellyfinHelper/Services/Recommendation/Playlist/`

- `IRecommendationPlaylistService.cs`
- `PlaylistSyncResult.cs`
- `RecommendationPlaylistService.cs`
- `PlaylistLibraryServices.cs`
- `HostedPlaylistInventory.cs`
- `PlaylistOwnerOperations.cs`
- `PlaylistCreationJournal.cs`
- `PlaylistExposureHistory.cs`
- `PlaylistPredictionCodec.cs`
- `PlaylistPublicationChecksum.cs`

`Jellyfin.Plugin.JellyfinHelper/Services/Recommendation/Scoring/`

- `CandidateFeatures.cs`
- `FeatureDerivationContract.cs` - Forward-only derivation provenance and uniform evidence cohorts outside the V6 vector
- `CreditFeatureImputation.cs` - Model-specific missing-credit handling without changing the V6 coordinates
- `DefaultWeights.cs`
- `EnsembleBlendBounds.cs` - Groups the per-user ensemble blend bounds (alpha min/max and genre-penalty floor) into one value, resolved from configuration with ensemble defaults
- `EnsembleScoringStrategy.cs`
- `EnsembleDiagnostics.cs`
- `HeuristicScoringStrategy.cs`
- `IScoringStrategy.cs`
- `IStrategySelector.cs`
- `IPerUserEnsembleRegistry.cs`
- `LearnedScoringStrategy.cs`
- `NeuralFeatureImportance.cs`
- `NeuralScoringStrategy.cs`
- `PerUserEnsembleRegistry.cs`
- `RankingMetrics.cs`
- `ScoreExplanation.cs`
- `ScoringHelper.cs`
- `StrategySelector.cs`
- `TrainingExample.cs`
- `TrainingObservationIdentityStore.cs` - Durable, checksummed user/title bindings and conservative alias-conflict quarantine
- `TrainingMath.cs` - Shared eligibility filtering, independent weighted validation loss and affine input-layer rebasing

The current input derivation (v4, still 41 V6 coordinates) keeps external inputs
independent of model means. Missing numeric fields use fitting-only model
imputation; undated opinions never gain freshness from publication. Current
fitting uses permanent alias bindings and cannot warm-start across changed input
contracts. Existing predictions and spent acceptance receipts remain unchanged.

- `TitleScoringMetadataSnapshot.cs` - Actual owning-title acquisition plus identity-checked, originally dated per-source numeric evidence; recorded feature vectors stay unchanged
- `TitleScoringMetadataSnapshotTests.cs` - Exact numeric capture, historical cutoffs and immutable recorded inputs

Both learning strategies filter effective sample weights before minimum-data
checks, normalization or optimizer updates. A batch below the optimizer's weight
floor does not change the model or advance the ensemble's example count.
Missing validation weight is unknown (`NaN`), never a perfect zero loss.

An explicitly supplied holdout determines validation MSE for the fitted model,
even when that holdout is insufficient. Neural internal validation is usable as
quality evidence only on a fresh model's first fit; warm or loaded models require
an independent holdout. Repeated-input split membership and statistic ordering
are stable while optimizer and dropout shuffles may vary between generations.
The training service continues to reserve its most recent examples for validation.

When normalization changes, the linear weights/bias or the MLP's first dense
layer are rebased to preserve the existing scoring function before fine-tuning.
MLP Adam moments and their timestep reset together only when input coordinates
actually change. Identity detection is exact, treats signed zero as zero, and
does not discard small representable changes through an epsilon tolerance.
Persisted model dimensions and weight versions remain compatible;
the heuristic rules and ensemble blend limits are unchanged.

`Jellyfin.Plugin.JellyfinHelper/Services/Recommendation/WatchHistory/`

- `IWatchHistoryService.cs`
- `LanguageProfileEntry.cs` - Tracks chosen vs forced audio-language counts with a weighted preference score
- `UserWatchProfile.cs`
- `WatchHistoryService.cs`
- `WatchedItemInfo.cs`

`Jellyfin.Plugin.JellyfinHelper/Services/Seerr/`

- `ISeerrIntegrationService.cs`
- `SeerrCleanupResult.cs` - Result model with checked/expired/deleted/failed counts for a Seerr cleanup run
- `SeerrIntegrationService.cs`
- `SeerrMainSettings.cs` - Model of Seerr main settings response used for connection testing
- `SeerrMedia.cs` - Model of media info (type, TMDB ID, status) attached to a Seerr request
- `SeerrMediaStatus.cs` - Overseerr media availability status constants (PartiallyAvailable=4, Available=5); distinct from request lifecycle status
- `SeerrMediaDetails.cs` - Model of Seerr movie/TV detail response resolving a display title from title or name
- `SeerrPageInfo.cs` - Pagination metadata model (page, pages, results, pageSize) from the Seerr API
- `SeerrRequest.cs` - Model of a single Seerr media request (id, createdAt, status, media)
- `SeerrRequestPage.cs` - Model of a paginated Seerr /api/v1/request response with null-safe results list

`Jellyfin.Plugin.JellyfinHelper/Services/Seerr/Discovery/`

- `AllowedQualityProfile.cs`
- `DiscoveryCacheService.cs`
- `DiscoveryDismissalIdentityStore.cs`
- `DiscoveryFeedbackEntry.cs`
- `DiscoveryFeedbackResult.cs`
- `DiscoveryDismissedItem.cs`
- `DiscoveryFeedbackStore.cs`
- `DiscoveryFeedbackRecoveryJournal.cs`
- `DiscoveryInteractionStatus.cs`
- `DiscoveryRecommendation.cs`
- `DiscoveryResult.cs`
- `ExternalCandidateFeatureBuilder.cs`
- `IDiscoveryFeedbackStore.cs`
- `ISeerrDiscoveryService.cs`
- `NullableDateTimeConverter.cs`
- `ParentalRatingHelper.cs`
- `SeerrCastMember.cs`
- `SeerrCredits.cs`
- `SeerrCrewMember.cs`
- `SeerrDiscoveryService.cs`
- `SeerrMediaDetailResponse.cs`
- `SeerrPermissionExtensions.cs`
- `SeerrPermissions.cs`
- `SeerrQualityProfile.cs`
- `SeerrRootFolder.cs`
- `SeerrServiceInfo.cs`
- `SeerrUser.cs`
- `SeerrUserPage.cs`
- `SeerrUserPageInfo.cs` - Pagination metadata model for paginated Seerr user API responses
- `TmdbDiscoverItem.cs`
- `TmdbDiscoverMediaInfo.cs` - Seerr mediaInfo (status) on a discover item; drives IsAlreadyAvailable to drop titles already in the library
- `TmdbDiscoverResponse.cs`
- `TmdbGenreMap.cs`
- `UserRequestPermissionResult.cs`

`Jellyfin.Plugin.JellyfinHelper/Services/Statistics/`

- `IArrOrphanProtectionService.cs` - Contract for optional, bounded Arr ownership snapshots
- `ArrOrphanProtectionService.cs` - Reuses the secured Radarr/Sonarr integration for additional, non-destructive orphan protection
- `OrphanProtectionSnapshot.cs` - Scan-local positive folder ownership and scoped uncertainty without sibling/path-prefix collisions
- `IMediaStatisticsService.cs` - Interface for the service that calculates media file statistics per library type
- `IStatisticsCacheService.cs` - Interface for persisting and loading the latest full statistics scan to/from disk
- `LibraryStatistics.cs` - Per-library statistics model: file sizes/counts, codec/quality breakdowns, health checks
- `MediaStatisticsResult.cs` - Aggregated media scan result grouping libraries by type with computed totals
- `MediaStatisticsService.cs` - Recursively scans libraries computing size, codec, resolution, and health statistics
- `MediaStatisticsUserDataSource.cs` - Reads enabled users and local watch data without retaining scan state or performing provider requests
- `WatchedUserDetail.cs` - Per-file per-user watch detail DTO (username, play count, last played)
- `StatisticsCacheService.cs` - Persists the latest statistics result to disk as JSON via atomic write

`Jellyfin.Plugin.JellyfinHelper/Services/Timeline/`

- `BaselineDirectoryEntry.cs`
- `GrowthTimelineBaseline.cs`
- `GrowthTimelinePoint.cs`
- `GrowthTimelineResult.cs`
- `GrowthTimelineService.cs`
- `IGrowthTimelineService.cs`
- `ILibraryInsightsService.cs`
- `LibraryInsightEntry.cs`
- `LibraryInsightsResult.cs`
- `LibraryInsightsService.cs`
- `TimelineAggregator.cs`

`Jellyfin.Plugin.JellyfinHelper/js/`

- `discovery-sidebar.js`
- `native-tabs.js`


### Service Registration

Most services are registered as **singletons** in `PluginServiceRegistrator.cs`:

```csharp
serviceCollection.AddSingleton<ICleanupConfigHelper, CleanupConfigHelper>();
serviceCollection.AddSingleton<ICleanupTrackingService, CleanupTrackingService>();
serviceCollection.AddSingleton<ITrashService, TrashService>();
serviceCollection.AddSingleton<IPluginConfigurationService, PluginConfigurationService>();
serviceCollection.AddSingleton<IPluginLogService, PluginLogService>();
serviceCollection.AddSingleton<IMediaStatisticsService, MediaStatisticsService>();
serviceCollection.AddSingleton<IFolderBrowserService, FolderBrowserService>();
// (additional services omitted for brevity - see PluginServiceRegistrator.cs for the complete list)
```

A few registrations use other lifetimes where appropriate:

```csharp
serviceCollection.AddScoped<ModelBindingLogFilter>();                    // per-request action filter
serviceCollection.AddHostedService<DiscoverySidebarInjectionService>();  // startup re-injection of the sidebar script
serviceCollection.AddHttpClient("ArrIntegration", /* ... */);            // named HttpClient factories
```

### TaskMode Pattern

All cleanup tasks follow the three-mode pattern:

```csharp
public enum TaskMode
{
    Deactivate,  // Skip entirely - no work done
    DryRun,      // Analyze and report - no changes made
    Activate     // Full execution - changes applied
}
```

Each task receives its mode from `PluginConfiguration` and logs differently based on mode.

### Recommendation System Architecture

The ML recommendation system uses a layered scoring approach:

```text
User Watch History → Feature Extraction (41 features) → Scoring Strategy → Ranked Results
                                                              ↑
                                                    ┌─────────┴──────────┐
                                                    │  EnsembleScoringStrategy  │
                                                    │                          │
                                                    │  α × Learned (SGD)       │
                                                    │  + (1-α) × Heuristic     │
                                                    │  + β × Neural (MLP)      │
                                                    │  × genre penalty          │
                                                    └──────────────────────────┘
```

- **HeuristicScoringStrategy**: Fixed hand-tuned weights, always available
- **LearnedScoringStrategy**: Linear model trained via SGD on implicit feedback
- **NeuralScoringStrategy**: 4-hidden-layer MLP (41→82→96→48→24→1) with complete Adam checkpoints
- **EnsembleScoringStrategy**: Blends all three with dynamic α/β weighting

Training uses implicit feedback: previously recommended items are compared against current watch data to generate labeled training examples. The EnsembleScoringStrategy records a rolling history of training quality metrics (validation loss, P@K, R@K, NDCG@K) that are persisted across server restarts for future trend analysis.

### Seerr Discovery Architecture

Seerr Discovery extends the recommendation system to suggest external (not-yet-in-library) content by querying the configured Overseerr/Jellyseerr instance:

```text
UserWatchProfiles → Genre/People/Language preferences
                         ↓
         TMDb Discovery via Seerr API (genre + language endpoints)
                         ↓
         Deduplication + Parental Rating Filter + Arr Exclusion
                         ↓
         Phase 1: Pre-score all candidates (genre/rating/recency only)
                         ↓
         Phase 2: Enrich top-20 with credits (actors/directors via Seerr)
                         ↓
         Phase 3: Final score with EnsembleScoringStrategy (full 41 features)
                         ↓
         Top-10 per user → DiscoveryCacheService → Frontend
```

- Coupled to **Seerr configuration** (URL + API Key) - independent of Seerr Cleanup task mode
- Runs as part of `HelperCleanupTask` when `RecommendationsTaskMode != Deactivate`
- Uses `ExternalCandidateFeatureBuilder` to construct the same 41-feature vector used for internal recommendations
- Results persisted to `jellyfin-helper-discovery-results.json` with in-memory cache
- Request submission via `POST /JellyfinHelper/Discovery/Request` with optional Seerr user/server/profile mapping

**Out-of-band request reconciliation:** `SeerrDiscoveryService.ReconcileRequestedItemsAsync(jellyfinUserId, ct)` folds requests a user made outside the discovery UI (e.g. directly in Jellyseerr) back into discovery. It resolves the Jellyfin user to their Seerr user id, paginates `GET /api/v1/request?requestedBy={seerrUserId}`, intersects the returned `(tmdbId, mediaType)` keys with the user's cached recommendations, and for each match records a positive `Requested` feedback signal (`IDiscoveryFeedbackStore.RecordRequested`) and marks it in the cache (`DiscoveryCacheService.MarkAsRequestedAsync`), so the item leaves the visible pool and the next backfill item takes its slot, exactly like an in-discovery request. It is **fail-safe**: an unresolvable user, any Seerr HTTP/JSON error, or an incomplete pagination returns 0 and touches neither the feedback store nor the cache. It runs from two callers: lazily on the view-load path (`UserDiscoveryController.GetMyDiscoveryResults`, throttled per-user via `BuildReconcileKey` for `ReconcileTtl`) for instant UX, and authoritatively at the top of `GenerateForUserAsync` during the scheduled run so training benefits even for users who never open the sidebar.

### Discovery Tab & Script Injection

Discovery results are also displayed on the Jellyfin home screen. The plugin injects
its own script into `index.html` and registers the tab against Jellyfin's own tab
strip, so no third-party tab or injection plugin is required:

```text
Any GET /web request
        ↓
ScriptInjectionStartupFilter (IStartupFilter middleware)
    - only GET requests under /web
    - buffers the body, strips Accept-Encoding / Range / conditional headers
    - only rewrites a 200 text/html response that is not already patched
        ↓
    index.html serves <script plugin="Jellyfin Helper" src=".../Discovery/My/script" defer>
        ↓
    discovery-sidebar.js + native-tabs.js run in the browser:
      1. Wait for ApiClient, load i18n strings from /JellyfinHelper/Translations
      2. Probe /Discovery/My on the Home page
      3. native-tabs.js appends the tab button + panel to Jellyfin's tab strip
      4. discovery-sidebar.js renders cards into that panel and injects the sidebar link
```

**Why a middleware and not a disk write:** the response is patched on the way out,
so the mechanism survives Jellyfin web updates, works on read-only installs, and
never touches the web root. The transformer normalizes the served script tag and
preserves the original response if transformation fails. Plugin startup and
uninstall do not modify the web directory.

**Native tab registry:** `js/native-tabs.js` exposes `window.JellyfinHelperTabs`
(`register`, `unregister`, `focus`). It reconciles indices with other tabs, keeps a
stable `jfhTab=<id>` deep link next to Jellyfin's positional `tab=N`, and falls back
to a header-tray button when the Jellyfin 12 experimental layout hides the tab strip.

**Task Mode Coupling:** Discovery generation shares the `RecommendationsTaskMode` setting. There is no separate toggle. When `RecommendationsTaskMode` is set to `Deactivate`, no Discovery recommendations are generated. This is intentional: Discovery depends on the same watch profile data that the Recommendations engine produces.

### Discovery API Endpoints

| Method | Route | Auth | Description |
|--------|-------|------|-------------|
| `GET` | `/JellyfinHelper/Discovery` | Admin | All users' cached discovery results |
| `GET` | `/JellyfinHelper/Discovery/Users` | Admin | List Seerr users (for request attribution) |
| `GET` | `/JellyfinHelper/Discovery/Services/{type}` | Admin | Radarr/Sonarr service info (profiles, root folders) |
| `POST` | `/JellyfinHelper/Discovery/Request` | Admin | Submit request with server/profile/rootFolder overrides |
| `GET` | `/JellyfinHelper/Discovery/My` | User | Current user's own discovery results |
| `GET` | `/JellyfinHelper/Discovery/My/script` | Anonymous | Serves `discovery-sidebar.js` embedded resource |
| `GET` | `/JellyfinHelper/Discovery/My/RequestPermissions/{serviceType}` | User | Whether the user may request from this Radarr/Sonarr, plus available profiles |
| `GET` | `/JellyfinHelper/Discovery/My/Services/{serviceType}` | User | User-visible service info for the given type |
| `GET` | `/JellyfinHelper/Discovery/My/ExternalLinks` | User | Configured external links surfaced in the sidebar |
| `POST` | `/JellyfinHelper/Discovery/My/Request` | User | Submit request as linked Seerr user (no overrides) |
| `POST` | `/JellyfinHelper/Discovery/My/Dismiss` | User | Dismiss a discovery item (training feedback signal) |

## Configuration Page Build System

### Overview

The plugin's configuration page is a **single HTML file** (`configPage.html`) that Jellyfin serves as an embedded resource. To keep development manageable, the HTML is composed at build time from modular source files.

### Build Process

```text
configPage.template.html (shell with placeholders)
    ├── css/*.css           → injected into <style> block
    └── js/*.js             → injected into <script> block
    ═══════════════════════
    → configPage.html       (generated, do not edit directly)
```

The `ComposeConfigPage` MSBuild task (`BuildTasks/ComposeConfigPage.cs`) runs during build:

1. Reads `configPage.template.html`
2. Finds the `/* CSS_CONTENT */` placeholder → injects all CSS files (ordered)
3. Finds the `/* JS_CONTENT */` placeholder → injects all JS files (ordered)
4. Writes the composed `configPage.html`

### File Ordering

`ComposeConfigPage` has no ordering arrays of its own. It concatenates whatever
list of files MSBuild passes in. The canonical order is defined by the `CssModule`
and `JsModule` `ItemGroup`s in `Jellyfin.Plugin.JellyfinHelper.csproj`:

```
# CSS order (csproj CssModule items)
Shared.css, Overview.css, Codecs.css, Health.css,
Trends.css, Settings.css, ArrIntegration.css,
Recommendations.css, Logs.css

# JS order (csproj JsModule items)
Shared.js, UiPrimitives.js, Overview.js, Codecs.js, CodecsExplorer.js, Health.js,
Trends.js, Settings.js, ArrIntegration.js,
Recommendations.js, Logs.js, FolderBrowser.js, Main.js
```

`Shared.css`/`Shared.js` must be first (shared utilities). `Main.js` must be last because its tab routing calls into functions defined by every earlier module. `ComposeConfigPage.cs` emits the outer IIFE for the tab modules; `UiPrimitives.js` owns a guarded inner IIFE because it is also served to Discovery independently.

### Adding a New Tab

1. Create `css/YourTab.css` and `js/YourTab.js`
2. Add the filenames to the `CssModule`/`JsModule` `ItemGroup`s in `Jellyfin.Plugin.JellyfinHelper.csproj`, in the correct order
3. Add the tab button and content div to `configPage.template.html`
4. Register the init function in `Main.js`'s tab routing
5. Build to regenerate `configPage.html`

### Important Rules

- **Never edit `configPage.html` directly.** It's overwritten on every build
- **Always edit the source files** in `css/`, `js/`, or `configPage.template.html`
- The `docs/` folder hosts the GitHub Pages demo. Its `css/`, `js/`, and `i18n/`
  subfolders are **generated, not committed** (they are `.gitignore`d). Only
  `docs/index.html`, `docs/.nojekyll`, and `docs/mock/` are tracked. The assets are produced two ways:
  - locally with `dotnet build -p:SyncDocs=true` (the `SyncDocsAssets` MSBuild
    target mirrors `css/`, `js/`, and `i18n/` into `docs/`), and
  - in CI by `.github/scripts/prepare-demo-site.ps1` (run from
    `.github/workflows/pages.yml`) before the Pages deploy.

### JavaScript Guidelines

- All JS runs inside an IIFE (Immediately Invoked Function Expression), no global pollution
- Prefer `var` for broader compatibility; `const`/`let` and arrow functions are acceptable
  in utility/helper code (e.g., `Shared.js`) where Jellyfin web client supports ES6+
- Use `T('key', 'fallback')` for all user-visible strings (i18n support)
- Use `apiGet()` / `apiPost()` helpers for API calls (handles auth headers)
- Use `escHtml()` for any user-provided content inserted into HTML

### CSS Guidelines

- Prefix all classes with the tab name (e.g., `recs-*` for Recommendations)
- Support both dark and light modes via `@media (prefers-color-scheme: light)`
- Use relative units (`em`, `%`) for responsive layouts
- Keep specificity low, avoid `!important`

## Adding a New Feature

### New Cleanup Task

1. Create the task class in `ScheduledTasks/` implementing the task pattern
2. Add a `TaskMode` property to `PluginConfiguration`
3. Register the task in `HelperCleanupTask.cs`'s execution pipeline
4. Add UI controls in `js/Settings.js` and `configPage.template.html`
5. Add backup support in `BackupData.cs`, `BackupService.cs`, `BackupValidator.cs`, `BackupSanitizer.cs`
6. Add i18n keys to all language files in `i18n/`
7. Write tests covering all three modes

### New API Endpoint

1. Create or extend a controller in `Api/`
2. Use `[Authorize(Policy = "RequiresElevation")]` for admin-only endpoints where applicable
3. Add request/response DTOs and validation
4. Register required services in `PluginServiceRegistrator.cs`
5. Add integration/unit tests for success and failure paths
IndexHtmlTransformer.cs
ScriptInjectionStartupFilter.cs
IndexHtmlTransformerTests.cs
ScriptInjectionStartupFilterTests.cs
native-tabs.js

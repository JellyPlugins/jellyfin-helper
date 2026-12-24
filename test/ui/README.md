# Jellyfin Helper - UI JavaScript Tests (Vitest)

Fast unit tests for the dashboard scripts (`PluginPages/js/`) and the
Discovery sidebar (`js/discovery-sidebar.js`). They load the real shipped
sources in order and drive the actual functions, so visibility rules and
validators are pinned without a browser.

## What it covers

| Area | File |
|---|---|
| Shared helpers (bytes, escaping, thresholds, paths) | `tests/shared-utils.test.ts` |
| Modal focus, keyboard tabs, hidden panels, animation reversal/resize/deadline teardown, stable Discovery cards, reduced motion and toast lifetimes | `tests/ui-primitives.test.ts` |
| Shared trees, dialogs, api errors, indicators | `tests/shared-trees.test.ts`, `tests/shared-indicators.test.ts`, `tests/shared-indicators-behavior.test.ts` |
| Reviewed edge cases pinned (tree key decode, dir icon, zero coercion, union dedup, capped note, ensemble share) | `tests/shared-safety.test.ts` |
| Settings visibility (Discovery access, Trakt row, Recs tab, Seerr state) | `tests/settings-visibility.test.ts` |
| Settings form (payload, save, multiselect, backup, trash dialogs) | `tests/settings-form.test.ts`, `tests/settings-behavior.test.ts`, `settings-trash-dialog.test.ts` |
| Trash path validation | `tests/trash-path.test.ts` |
| Dashboard tabs, shell, scan lifecycle | `tests/main-tabs.test.ts`, `tests/main-shell.test.ts`, `tests/main-lifecycle.test.ts` |
| Codecs math, donuts, drilldown, reorder | `tests/codecs.test.ts`, `tests/codecs-core.test.ts` |
| Codecs interactions (tooltips, drag & drop, keyboard reorder, card-order saves) | `tests/codecs-interactions.test.ts` |
| Explorer bitrate maps, pills, paths, render | `tests/explorer-bitrate.test.ts`, `tests/codecs-explorer.test.ts` |
| Explorer helper edge cases (dimension index, filter intersection) and full behavioral coverage | `tests/codecs-explorer-interactions.test.ts`, `tests/codecs-explorer-coverage.test.ts` |
| Arr instances render, collect, add, remove, test | `tests/arr-integration.test.ts` |
| Recommendations cards, requests, diagnostics | `tests/recommendations.test.ts`, `tests/recommendations-flow.test.ts` |
| Selected-user Cold/Warm prior and provisional/verified mix, Neural absence, precise rounding, bounded/stale caches, escaped v6 feature metadata and honest calibration comparisons | `tests/ensemble-effective.test.ts` |
| GitHub Pages mock diagnostics: canonical v6 catalogue, bounded/effective shares, honest global/personal/prior labels and detached responses in the real admin renderer | `tests/demo-ensemble.test.ts` |
| Trends math, charts, insights | `tests/trends.test.ts`, `tests/trends-render.test.ts`, `tests/trends-interaction.test.ts` |
| Health checks, trash section and overview | `tests/health-overview.test.ts`, `tests/health-trash.test.ts` |
| Logs tab and log level | `tests/logs-tab.test.ts`, `tests/logs-level.test.ts` |
| E2E mock Seerr log control-character escaping (no network listener) | `tests/mock-seerr-log.test.ts` |
| E2E temporary-account playlist cleanup, identity prevalidation, all-settled failure ordering and cold-start fixture isolation | `tests/playlist-fixture.test.ts` |
| Shipped statistics fixture backup-failure/uncertain-write restoration and per-user observed-seed hook budget (no Docker or network) | `tests/e2e-statistics-fixture.test.ts` |
| E2E canary containment: pre-cleanup snapshots, missing/changed/unreadable files and partial planting, using the actual filesystem helpers | `tests/e2e-canary-fixture.test.ts` |
| Folder browser dialog and navigation | `tests/folder-browser-dialog.test.ts`, `tests/folder-browser-paths.test.ts` |
| Discovery bundle load + double-init guard (the tab matrix needs real layout, see e2e `discovery-native-tab.ui.spec.ts`) | `tests/discovery-load.test.ts` |
| Discovery sidebar helpers (escaping, cache, toasts, renderers) | `tests/discovery-helpers.test.ts` |
| Discovery impressions (opaque deliveries, refreshed/protected cards, stale acknowledgements, tab/page response races, evicted receipts, retries and session isolation) | `tests/discovery-impressions.test.ts` |
| SIMKL next to Trakt in Discovery (tab matrix, one service failing, history states, sync requests and polling, reload on a changed history, account switches, links, narrow tab bar) | `tests/discovery-simkl.test.ts` |
| Shipped client lifecycle (logout, account replacement, stale dialog events, data source isolation after token or client replacement, refreshed/reordered/hidden-backfill own-pool Trakt exclusion, request-time tab switches and consumed-title profile selection, both drawer layouts) | `tests/discovery-lifecycle.test.ts` |
| Native Home tab registry (indices, deep links, header fallback, focus) | `tests/native-tabs.test.ts` |
| Shared host lifecycle (authentication ordering, history changes, hook ownership) | `tests/client-lifecycle.test.ts` |
| Compose-order sync guard (.csproj vs loader) and MSBuild UI runner error handling | `tests/csproj-order.test.ts` |
| README drift guard (every test file documented) | `tests/docs.test.ts` |

## Running it

```bash
cd test/ui
npm install --ignore-scripts --no-audit --no-fund  # npm ci once package-lock.json exists
npm test                # single run, no gate
npm run test:coverage   # run + coverage gate (fails below the mark)
```

`dotnet test` runs this suite automatically when `test/ui/node_modules`
exists (skip otherwise). Set `RunVitest=false` to opt out, e.g.
`dotnet test -p:RunVitest=false`.

The MSBuild runner uses the test/coverage command's exit code rather than parsing
test names as compiler errors (for example, a passing test named `error callbacks:`).
Failing tests or the coverage gate still fail `dotnet test` and abort deployment.

To select a different Vitest worker pool locally, pass its options through the combined runner:

```bash
dotnet test -p:VitestArguments="--pool=threads --maxWorkers=1"
```

## Coverage gate

`npm run test:coverage` instruments the real sources in `src/loader.ts`,
merges the per-process reports and enforces the mark in
`scripts/check-coverage.mjs` (lines 85 / branches 80, plus
`coverage/lcov.info` for Codecov). The run fails below the mark,
locally and in CI. Raise the numbers with every suite extension, never lower
them without a reason in the PR description.

## Adding a test

1. Add the `*.test.ts` file under `tests/`.
2. Add a row to the table above (the `tests/docs.test.ts` gate fails otherwise).
3. If the helper is new, append it to the expected list in `src/loader.ts`
   (test-only wiring; production files stay untouched).
4. Use `ajaxRouter` / `flush` from `src/apiStub.ts` rather than re-declaring them.

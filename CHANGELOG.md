# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project uses 4-part versioning (`x.x.x.x`) consistent with the Jellyfin plugin ecosystem.

## [Unreleased]

## [3.1.1.4] - 2026-12-11

### Highlights

- **More reliable recommendation learning.** Original feedback dates and working model snapshots are retained; displayed genres and reasons match the metadata used for scoring. This is not a claim of measured recommendation-quality improvement.
- **Discovery stays coherent across navigation and user changes.** Accepted requests, dismissals and button state remain consistent when you leave a tab or switch the selected user.
- **Global Trakt Trending does not require your own Trakt link.** It remains available when the administrator enables the official source; personal Trakt recommendations still require your link.
- **Metadata and posters respect certificate-validation settings.** Shared observations and recovered images retain the transport policy under which they were acquired.
- **Safer playlist and playback recovery.** Private playlist updates protect unrelated files and unresolved creation attempts; restored journals and native playback feedback retain their original chronology.
- **Incomplete Seerr cleanup scans do not delete requests.** Known partial inventories are deferred without increasing provider or page limits.
- **Private failure details stay out of the corrected logs.** Training and Discovery failure boundaries report useful error categories and numeric codes rather than private paths or raw exception payloads.
- **Requires Jellyfin 12.4.** No media, watch history or settings reset is required; the V6 model schema is unchanged. Direct .NET integrations should consult the concrete-type/constructor notes in `CONTRIBUTING.md`; user-facing recommendation interfaces remain unchanged.

### Technical details

### Changed

- **Provisional learning separates parameter updates from mixture changes.** When a joint update fails its calibration checks, the same fresh predictors can be tested at the previous model's fixed mixture. A strictly better, safe result may refresh parameters without increasing model participation, claiming independent ranking approval, or consuming acceptance observations. Worse updates still retain the working model.
- **The final Learned refit retains its best eligible calibration checkpoint.** Later epochs cannot overwrite a better measured intermediate result. Calibration labels stay out of gradient fitting and normalization, independent acceptance observations stay separate, and refits without usable calibration keep their existing bounded training behavior.
- **Training diagnostics distinguish the compared alternatives.** Saved assessments and the dashboard show the attempted joint update, the optional fixed-mixture comparison and the selected calibration result. Missing measurements remain unavailable, and calibration error is not presented as independent ranking evidence.
- **Missing collaborative support uses evidenced fitting values.** Model refits learn this input's replacement value from finite, explicitly measured fitting examples, including genuine zero support. Unavailable inputs and held-out examples do not set the mean; existing frozen models keep their original priors until a safe refit is published.
- **Learned and Neural checkpoint selection use captured serving context.** Permanent calibration compares contextualized macro-user loss and supported ranking non-regression without supplying gradients or normalization data. Neural selects and restores matching parameter, optimizer and preprocessing state under the same reference clock as Learned; public metrics-only training remains separate from checkpoint selection.
- **Model preprocessing distinguishes local support from public popularity.** Policy-zero predictors retain their exact legacy vectors. New fitting records policy one, where the learned support coordinate uses fitting-only local evidence and external public popularity remains retrieval/cold-start metadata. Raw feature derivation and vector dimensions remain unchanged.
- **Ranking and source safety retain their evidence boundaries.** Equal scores receive tie-aware expected ranking metrics rather than identity-dependent discrimination. Supported library/external loss slices cannot be hidden by aggregate gains; homogeneous outcomes can establish loss safety, not independent ranking proof. Newly inspected acceptance identities are reserved and retained in receipts.

### Fixed

- **Discovery tab changes keep responses and impressions tied to their original view.** Late responses cannot replace another tab's cards, and stale impression callbacks cannot refresh a different source. Delivery validation remains enforced.
- **Model-state warnings keep personal file paths out of logs.** Oversized state files and load/save failures still report their warning category, size limit or numeric error code without exposing personal paths or raw exception payloads.
- **Discovery handles same-panel navigation and overlapping refreshes.** Own-source refresh and renewal reads share their in-flight request; observer replacement does not lose successful same-delivery acknowledgements. Confirmed actions reconcile the current grid without running an earlier view's animations or refill, and a surviving loading panel resumes under the new route.
- **Trakt posters recover without replacing prediction evidence.** Verified late status data and bounded cached-result recovery fill missing images only. Existing posters, scores and feature snapshots stay intact; recovery coalesces concurrent callers, backs off after failure, and rechecks source permissions, cache identity and expiry before returning a result.
- **Poster retries retain the identity of their scored cache entry.** Partial image recovery cannot invalidate an otherwise current prediction after its cooldown. Raw trending-pool expiry and replacement still revoke the entry; failed-image retries follow the image URL rather than unrelated card markup changes.
- **Discovery shares cold Trakt reads and preserves pending visibility work.** Same-visit foreground callers and trending preloads share one GET, pending impressions are not duplicated by route/observer replacement, and immediate consumed-card cleanup transfers keyboard focus. Deferred same-view removal retains its original refill intent without refilling a later visit.
- **Retirement evidence survives unpublished training attempts.** Journal rewrites preserve retirement timestamps and cumulative revision protection until an accepted replacement supersedes the retired model. Standalone checkpoint selection filters fitting rows using the same cohort as gradient training.
- **Journal diagnostics stay bound to the published bundle.** Unsupported-policy receipts retain their trusted revision even without a journal; retirement records cannot restore removed-model diagnostics, and same-revision fixed-refresh measurements must match the bundle's mixture, loss and support. Each fitting pass clears checkpoint evidence under its model lock.
- **Replacement observers retain visibility retries.** Pending impression work remains single-send; a replaced observer can renew the same rejected delivery or retry one interrupted send without repeating user actions. Trakt delivery renewals share the foreground GET for the same visit.
- **Poster recovery retains original status evidence.** Cached details carry status validated from the complete provider response, rather than reconstructing requests or nested identity from a reduced DTO. Personal fetches carry the stored cache lease separately from their filtered response.
- **Discovery keeps rejected actions and unfinished refills coherent across navigation.** Rejections invalidate the delivery actually submitted even after its card is detached, without repeating the action. A surviving same-source, same-session panel restarts an unfinished refill under its new Home view while stale responses remain rejected. Visibility retry tests require a newly installed observer before delivering its initial entry.
- **Optional poster recovery respects caller cancellation.** Cancelled callers do not receive a successful partial hydration result; provider timeouts and optional image failures remain non-fatal.
- **Model lifecycle receipts distinguish evidence, publication and withdrawal.** Definitive no-selection results suppress unchanged policy-upgrade refits without publishing parameters or spending acceptance evidence; changed effective evidence permits reconsideration, and failed receipt writes remain retryable. Freshly approved historical restorations retain their fitting time but carry a new publication time, while cumulative withdrawal protection remains attached to the revision actually withdrawn rather than the highest revision ever observed.
- **Model journals cannot announce an uncommitted refresh.** Pending writes do not expose selected-model measurements; completed decisions belong to the committed model revision. Calibration selection and admission share one captured UTC reference, frozen comparisons retain matching component evidence, and insufficient calibration does not repeatedly retrain an unchanged old-policy model.
- **Unsupported operating policies do not erase spent evidence.** Valid identity receipts and required ledgers remain recoverable independently of provisional serving-policy compatibility; unsupported checkpoints cannot serve or use schema-only recovery, and fresh independent acceptance remains required for replacement.
- **Predictor compatibility cannot prevent verified retirement or evidence recovery.** Publication timestamp validity stays separate from revision/identity receipts, and unknown-policy checkpoints can be retired only after their required ledger is verified. Eviction reports confirmed deletion rather than an unsuccessful attempt.
- **Replay and retirement follow the model actually involved.** No-selection receipts use the same compatible Neural prior as fitting and include the Learned seed for bundle-less scopes. Durable retirement revision boundaries survive clock rollback; preserved fixed-refresh diagnostics retain their serving provenance even after a later cycle changes its reason. Diagnostic collections compare detached values across JSON reloads.
- **Observed outcomes do not borrow unrelated clocks or provenance.** Prediction time, supporting outcome time and acquisition origin are retained separately. Undated opinions and old completions cannot become fresh evidence through recommendation membership or partial replay; legacy uncertainty remains explicit rather than inventing dated outcomes. Library contrast views remain unobserved and preserve their original prediction boundary.
- **Discovery retrieval is deterministic and preserves missingness.** Trakt movie/show offsets retain unique source ranks after dropped records, score ties use identity tie-breaks, duplicate consolidation retains restrictive certification evidence, and supported thematic seeds do not depend on mapped genre routes. Missing list ratings can use bounded existing verification before the final floor; unavailable popularity does not masquerade as measured zero in cold-start priors.
- **Scoring time is separate from metadata acquisition time.** One captured reference controls recency, preferences and expiry. Same-pass enrichment is admitted only through bounded, scope-matching acquisition evidence, while historical cutoffs and genuinely future metadata remain rejected. Live poster recovery follows the captured preferred language.
- **Consumption retains unfinished UI work through navigation.** Removal intent is recorded before request delays, dismissal fades and protected-dialog exit animations. Same-source/session views can resume suspended refills across Home navigation; reduced Trakt caches stop claiming freshness, and repeated navigation cannot multiply one removal's intent. Stale callbacks and unrelated sources remain excluded.

### Tests

- Regression tests cover helpful and harmful fixed-mixture refreshes, trust and evidence boundaries, old snapshot compatibility, persistence and replay, model-state log privacy, plus tab/page response races and delivery renewal. Final verification results are reported separately; no live recommendation-quality improvement is claimed.
- Fixed-profile, credential-free Discovery replays compare no enrichment, the production bounded frontier and a fully enriched fixture oracle. They distinguish deterministic ordering, missing-information loss and final selection without increasing production provider budgets or fabricating relevance labels.

## [3.1.1.3] - 2026-12-08

### Changed

- **More precise background-task progress.** Long recommendation and metadata work reports completed work instead of leaving the Helper Cleanup percentage unchanged for most of the run. Progress gives expensive phases more room and reaches 100% only after the final statistics and timeline work has finished.

### Fixed

- **Successful trickplay cleanup no longer produces a follow-up warning.** After an orphaned `.trickplay` folder is deleted or moved to trash, the scanner treats its missing original path as expected rather than warning that its subdirectories cannot be read.
- **Library cleanup respects cancellation and keeps confirmed counters.** Trickplay, empty-folder and subtitle cleanup stop between items on cancellation, and already confirmed actions remain counted when a later part of the run is cancelled. Empty-folder scans also check cancellation before removal. Incomplete scans of a folder prevent its deletion; a failed library-root listing can leave later folders unchecked until the next run. These cancellation checks do not apply within an ongoing trash purge.
- **Empty subtitle files count correctly when moved to trash.** A successful 0-byte move is distinguished from a failed move; subtitles already missing from disk do not add a new deletion to the Overview counters.
- **Broken links are repaired only from a complete candidate list.** A directory read that fails after finding one video cannot make an incomplete list look like an unambiguous replacement.
- **Statistics, activity and recommendation cache saves report their real outcome.** Failed writes to these caches retain existing data without a misleading saved/persisted message. Recommendation cache failures preserve working playlists when sync is enabled; disabling sync still removes old recommendation playlists even if the cache save fails. Recommendation Dry Run does not advance the saved batch-generation counter.

### Tests

- Regression checks cover cancellation, exact cleanup counters, empty-file moves, partial directory reads, cache-write failures and bounded task progress. Controlled timestamps stabilize feedback-recovery budget tests without increasing production capacity or weakening recovery checks. E2E assertions are maintained separately; no Docker E2E execution was performed for this local verification.

## [3.1.1.2] - 2026-12-03

The existing V6 model schema is unchanged. Keep the recommendation task in Activate mode to refresh available title details and let learning adapt; your media, watch history and saved feedback stay intact.

### Added

- **Title details from your existing media services.** Recommendations can share cached genres, story keywords, ratings, release dates and series details from Seerr, Trakt, Radarr and Sonarr where available. Scheduled runs refresh these details without making every card wait for a new provider lookup.
- **Improved learning from the titles you actually choose.** Recommendations learn relative preferences from a real choice among titles that were available at the time, alongside viewing history and explicit feedback. Model status distinguishes provisional learning from independently verified choice ranking.
- **Recommendation diagnostics and playlist recovery for administrators.** Read-only diagnostics expose provider health, cached metadata and missing recommendation inputs without fetching or training. An explicit recovery action lets an administrator resolve ambiguous playlist creation without deleting playlists.

### Changed

- **Personal matches go beyond broad genres.** Available title and story details better distinguish anime, western animation, children's programs, live action and reality shows. A shared genre or language alone does not establish narrative confidence.
- **More balanced, rotating recommendation lists.** Movies and series follow actual viewing preferences; exploration uses available coherent interests before generic alternatives, while preserving older evidenced interests and backfill when suitable matches are scarce. Known movie collections respect the next unfinished playable part, and recently published playlist titles become less prominent temporarily rather than permanently excluded.
- **Taste signals use better-grounded, multilingual metadata.** Titles match by provider ID and movie/series type, genres use stable IDs or multilingual aliases, and cast, writer, studio and story-keyword matches use verified identities where available. Ratings, release dates, production countries and series lifecycle retain their own evidence; unknown text without IDs is not universally translated or turned into guessed matches.
- **Personal affinities retain their content context.** Actor and voice-cast, director, writer and production-company interests use independent title evidence and available genre/story context rather than transferring a match indiscriminately to unrelated content. Background metadata refresh rotates through the full eligible viewing history instead of a fixed latest-title slice.
- **Learning preserves the original suggestion and outcome.** Confirmed requests and dismissals, including older feedback, retain their original action dates and prediction evidence across retries and restarts. Later metadata or visibility cannot renew old outcomes, starts and resumes are not completed viewing, and duplicate titles do not inflate independent learning evidence.
- **Discovery stays usable when providers are busy.** Bounded requests, caches and memory-aware background work preserve working results when optional metadata is malformed, a provider is slow or a refresh is incomplete; a skipped or cancelled background refresh does not withdraw detail or certification still needed by another caller. Request confirmation and retries stay tied to the original card, and invalidated or expired Trakt results cannot resurface as fresh suggestions.
- **Private playlists preserve their working list and context.** Metadata-rich selections retain their exact titles and prediction details through publication and recovery, with stable checksums across process restarts and operating systems and unchanged readback of older evidence; incomplete or unverifiable updates do not replace a working playlist. Current account, library and parental permissions remain authoritative, while replacement and uninstall cleanup protect manual playlists and unrelated files.

### Tests

- Published Codecov badges report **94% backend** and **98% UI** coverage. The full Docker E2E harness contains **411 tests in 58 files**.

## [3.1.1.1] - 2026-11-16

### Breaking

- **Recommendation Engine V6 requires fresh model fitting.** All three strategies now share 41 features. Older Learned/Neural parameter schemas are not loaded or converted; the recommendation task rebuilds models over subsequent Activate runs. Media, watch history, settings and spent acceptance-title identities stay intact, and loading never rewrites or deletes the old parameter files.

### Added

- **Coherent story matching across all recommendation strategies.** Fine content affinity, narrative support and a bounded personal audience hint are shared model inputs, separate from raw tag-Jaccard, broad genres and language/technical labels.
- **Confirmed next-part collection confidence.** Provider-backed collections support the first unfinished playable movie in known release order, without skipping missing, unplayable, excluded or unresolved members.
- **Read-only ranking and model diagnostics.** Saved candidate traces explain selection and the actual final score without triggering generation. The admin tooltip exposes the real V6 schema and complete feature list; personal, provisional, verified and inherited-prior labels also work in the GitHub Pages demo.

### Changed

- **A clean 41-feature model contract.** Learned uses 41 coefficients; Neural uses 41 → 82 → 96 → 48 → 24 → 1 with 17,269 parameters. Heuristic weights are rebalanced within a positive budget of 1.0, with bounded confidence applied once after blending.
- **Cold and warm users have their own operating mixtures.** Healthy global predictors supply bounded starting priors; personal fitting adapts the mixture without confusing provisional participation with independent ranking approval.
- **Personal Discovery retrieves and enriches more fairly.** Evidenced provider-title recommendation routes replace existing variety slots without increasing retrieval calls. Up to 20 optional details share a 15-second per-user budget at three-way parallelism across score, personal, type and genre lanes. Mandatory certification checks keep their separate fail-closed budget.
- **Missing inputs stay distinct from genuine nonmatches.** Each model fits its own imputation means from training members only. Audio/subtitle evidence requires available metadata and valid personal playback provenance; historical features remain dated, self-excluded and detached from later edits.

### Fixed

- **Separate schema replacement from trust recovery.** Fully validated discarded V5 checkpoints with matching intact assessments permit fresh V6 provisional fitting without loading old predictors; damaged or missing trust receipts, required ledgers and withdrawal restrictions remain fail-closed. Successful replacements preserve spent identities and advance known model revisions.
- **Keep independent admission diagnostics during provisional serving.** Retain available observed acceptance-title counts and the original evidence limitation; store the target, attempted and selected calibration-only component comparisons separately, including retained-parameter fallbacks and unchanged-input replays.

- **Neural early stopping and restart restore complete training state.** Best-epoch and persisted checkpoints include matching Adam moments and timestep, so continuation does not pair old weights with a newer optimizer.
- **Normalization changes preserve model coordinates and clamp envelopes.** Negative/nonfinite deviations are rejected; legitimate zero deviations remain valid. Learned and Neural refits retain their saved imputation priors instead of copying normalization means.
- **Genre and language tags cannot manufacture narrative confidence.** The shared genre/language alias catalogues cover localized names, codes and provider labels, while real story settings such as "French revolution" remain usable. Disliked titles and partial playback alone do not become positive thematic references; audience hints are not blanket age or country bans.
- **Inactive-model retirement preserves trust and fallback.** Valid retirement receipts distinguish lifecycle removal from damaged trust data. Returning users may borrow a healthy global prior without releasing spent acceptance IDs, including legacy IDs; withdrawal, reserved-input and independent-recovery restrictions remain enforced.
- **Partial Arr remapping cannot prove an orphan.** Unresolved active or nested roots leave the affected scope uncertain without discarding confirmed ownership. Remote Windows/UNC and POSIX path comparisons follow their own semantics instead of the local operating system's case rules.
- **Admission and feedback retain their safeguards.** Immutable prediction snapshots, exact title-reuse ledgers, permissions, certification checks, duplicate protection and diversity remain independent of thematic confidence. Unseen suggestions do not become independent rejection evidence.

### Tests

- Local verification: **8,109 backend tests**, **1,771 UI tests**, **112 browser/documentation fixture tests**, **64 multilingual demo checks** and the **4-test per-user filesystem E2E group** passed; backend builds produced no warnings or errors.
- Published Codecov badges report **94% backend** and **97% UI** coverage. The full Docker E2E harness contains **411 tests in 58 files**; that inventory is separate from the targeted local E2E result above.

## [3.1.1.0] - 2026-11-12

**Note: Recommendation Engine V5 retrains your models.** Existing learned and neural models are replaced and trained again for the updated scoring and training rules. Keep the recommendation task in Activate mode to rebuild them over the next scheduled runs; your media, watch history and settings stay intact.

### Added

- **Discovery distinguishes popular suggestions from personal matches.** Cards without enough personal evidence now say "Not personalized" instead of showing a misleading match percentage.
- **Discovery tells you when availability is unchecked.** A title whose availability could not be verified shows "Unchecked" with an explanatory hint instead of offering a Request button.

### Changed

- **More relevant, varied personal Discovery lists.** Weak personal matches are filtered out, genres are balanced and no more than two titles from a verified collection fill the list. Trakt suggestions keep their source's ordering.
- **Taste matching works across metadata languages.** Translated genre names and combined TV genres now match the same tastes consistently. Missing metadata is treated as unknown rather than a negative preference, while displayed genre names stay familiar.
- **Collection suggestions follow your actual collections.** Linked Jellyfin collections and verified TMDb collection identities now drive continuation suggestions, without mistaking folder placement or similar names for membership or counting each episode as a separate series.
- **Discovery learns from cards you actually see.** Visible cards are confirmed, and requests or dismissals remain tied to the suggestions that were displayed. Unseen suggestions do not become training evidence just because they were generated.
- **Recommendation explanations follow the score.** The "Why" signal now reflects what actually changes the final score, including learned and neural scoring, rather than an approximate contribution that can point to the wrong reason.

### Fixed

- **Parental limits stay enforced through requesting.** Restricted profiles no longer receive titles with missing or unverified age ratings, and requests are checked against the current parental settings and rating-country policy before submission.
- **Favorites and partial playback are not mistaken for completed viewing.** Discovery distinguishes real playback from a favorite-only entry and does not treat a partially played title as finished, while those interactions can still inform your tastes.
- **Training cannot learn the answer before predicting it.** Recommendation learning uses the context recorded when a suggestion was made, and quality checks keep the same title out of training even when it appears as a duplicate library item or a Discovery candidate.
- **Playlist updates verify the user is still active.** A user who has been disabled, removed or cannot be checked is no longer given an updated recommendation playlist from stale results.
- **Touch controls keep a compact, readable layout.** Settings selectors and folder-name inputs avoid iOS focus zoom without oversized checkboxes or forced button heights crowding Discovery and Arr controls; larger text preferences remain respected.

### Tests

- Verified by 95% backend unit test coverage, 97% UI test coverage, and 406 end-to-end Docker tests.
- Regression coverage exercises visible-card feedback, parental checks at request time, unchecked availability, cold-start labels, localized genres, linked collections, missing metadata, independent title validation and inactive-user playlist safety.

## [3.1.0.1] - 2026-11-09

### Added

- **Keyboard navigation across the dashboard and Discovery.** Move between tabs with the arrow keys or Home/End and activate them with Enter or Space. Dialogs keep focus inside, close with Escape, and return you to the control that opened them; collapsed sections stay out of the tab order.

### Changed

- **Cleaner Discovery cards without an extra Details button.** Open the description and external links directly from the poster by clicking, tapping, or using Enter or Space. Escape closes the details, and missing or broken posters still let you open them.
- **More readable controls on phones and in light mode.** Larger touch targets, clearer contrast and visible keyboard focus make actions easier to use. Collapsible sections open and close smoothly, while reduced-motion preferences turn off movement without changing how the controls work.
- **Notifications give you time to read.** Messages have a close button and pause their dismissal timer while hovered, focused, or in a background browser tab.
- **Counts follow your language.** Large item counts and older activity dates now use your browser page's number and date formatting instead of one fixed format.

### Fixed

- **Discovery follows sign-in and sign-out immediately.** Its tab and sidebar entry appear after login and disappear on logout without a page refresh; changing accounts or servers clears the previous session's cards and dialogs.
- **Fast user switching keeps the correct results.** Delayed Discovery, watch-profile and activity responses can no longer overwrite a newer selection, including when that selection was already cached.
- **Discovery refreshes no longer interrupt a card you are using.** Open descriptions, keyboard focus and active request dialogs survive background updates. Requested or dismissed titles stay out of the current session's suggestion lists, including the other Discovery sources.
- **Cleanup totals count successful empty-folder moves.** Empty media and trickplay folders moved to trash now count as cleaned even when they contain zero bytes; failed moves no longer look like successful cleanup.
- **Trash and folder-browser checks reject unsafe linked paths.** Links in parent folders can no longer hide a protected system or Jellyfin directory from browsing and access checks, and a linked library root is not offered as trash content to move or delete.
- **A failed settings save does not skip the next trash-path confirmation.** Retrying a trash-location change asks what to do with existing trash again, rather than silently bypassing your choice.
- **Recommendation retraining keeps scores on the same scale.** When growing watch history changes how taste signals are normalized, existing learned weights are adjusted before training continues instead of being interpreted on the wrong scale.
- **Recommendation models need genuine training and quality evidence.** Ignored or expired examples no longer inflate training progress, and checks use independent validation results rather than reusing data the model has already learned from.

### Tests

- Verified by 94% backend unit test coverage, 97% UI test coverage, and 404 end-to-end Docker tests.
- Browser fixtures cover poster-based Discovery details, keyboard and touch controls, focus restoration, light/dark themes and reduced motion in Chromium and WebKit without needing Docker. Regression tests also cover stale user responses, trash-path safety, empty-folder totals and recommendation training consistency.

## [3.1.0.0] - 2026-10-31

### Breaking

- **The Custom Tabs and File Transformation plugins are no longer needed.** The Discovery Home tab and the script injection are now built into the Helper. Remove the old Discovery tab from Custom Tabs settings when upgrading. Keep unrelated custom tabs and the plugins they need, or uninstall those plugins if nothing else uses them.
- Verified by 94% backend unit test coverage, 97% UI test coverage, and 404 end-to-end Docker tests.

### Changed

- **Discovery renders a native Home tab.** The tab is registered against Jellyfin's own tab strip, keeps a stable `jfhTab` deep link next to Jellyfin's positional `tab=N`, and falls back to a header-tray button when the Jellyfin 12 experimental layout hides the tab strip.
- **The script is injected at request time.** An `IStartupFilter` middleware patches `GET /web` responses in the plugin's own pipeline, so injection survives Jellyfin web updates and works on read-only installs without writing to the web root.
- **Setup instructions are gone from Settings.** Discovery works out of the box once the user-access toggle is on, so the copy-paste steps and the copy button were removed and the remaining hint is one line.
- **Session changes clear Discovery completely.** Logout and account replacement remove cards, navigation, popups, and cached permissions, and pending responses cannot restore content from an earlier session.
- **Dialog actions remain bound to their session.** Queued clicks and keyboard events from a retired dialog cannot submit requests or close a replacement dialog after logout or account changes.
- **Reopening Discovery refreshes its data.** Retained panels refresh without rebuilding their shell, and selecting Home or Favorites clears the Discovery deep link before reload.
- **Browser history restores the selected Home panel.** Back and forward navigation selects Home, Favorites, or Discovery correctly when Jellyfin retains the page, without adding history entries during restoration.
- **Discovery navigation remains available with empty results.** The sidebar follows feature access rather than result count and moves into the modern drawer when it mounts.
- **The sidebar follows the session and page lifecycle.** Late drawer links and same-route view changes restore Discovery without a refresh or a native-tab click.
- **Delayed tab completions cannot replace a newer selection.** Rapid navigation and browser history preserve the requested Discovery route and repair overwritten panel markers.
- **Read-only upgrades are normalized in the served response.** Older script tags are replaced with one current tag, or removed when Discovery access is disabled, even if startup cleanup could not change the file.

### Tests

- Security regression coverage exercises delayed data responses and retired dialog events after token and API client replacement in both layouts.
- Navigation regressions cover overlapping tab completions, late Home-link attributes, and non-bubbling view events. Interactive login covers desktop navigation and opens Discovery from the narrow-layout sidebar before activating the native control.
- Sidebar end-to-end tests target the actual drawer opener, reject the user menu, and verify the active drawer rather than assuming a drawer exists in the modern desktop layout.
- The end-to-end suite no longer stages Custom Tabs or File Transformation; only the official Trakt plugin is staged for the Trakt layout specs. New native-tab coverage guards injection, registration, the deep link, reload, and the access-disabled case.

## [3.0.1.4] - 2026-10-26

### Changed

- **Updated to Jellyfin 12.4.** The plugin is built, tested, and released against Jellyfin 12.4 and now declares ABI `12.4.0.0`, so it installs and loads on 12.4 servers.
- **Switched** from Dependabot to Renovate
- **Updated** TypeScript, Vitest, Playwright, StyleCop, Node, and xUnit dependencies to the latest versions
- **Adjusted** the code to accommodate the dependency upgrades without changing the plugin’s behavior
- **Documentation reflects the new baseline.** README badges, compatibility notes, and the contributor setup instructions now name Jellyfin 12.4 as the required server version. Jellyfin 10.x users stay on v2.1.0.6.

### Tests

- Verified by 94% backend unit test coverage, 97% UI test coverage, and 369 end-to-end Docker tests.

## [3.0.1.3] - 2026-10-23

### Changed

- **Updated to Jellyfin 12.3.** The plugin is built, tested, and released against Jellyfin 12.3 and now declares ABI `12.3.0.0`, so it installs and loads on 12.3 servers. All server references (`Jellyfin.Controller`, `Jellyfin.Model`, `Jellyfin.Database.Implementations`) moved to `12.3.0`, and the dependency lock file was regenerated accordingly.
- **End-to-end suite runs on Jellyfin 12.3.** The Docker stack pins `jellyfin/jellyfin:12.3` and the generated plugin metadata targets `12.3.0.0`, so every release is verified against the exact server version it ships for.
- **Documentation reflects the new baseline.** README badges, compatibility notes, and the contributor setup instructions now name Jellyfin 12.3 as the required server version. Jellyfin 10.x users stay on v2.1.0.6.

### Tests

- Verified by 94% backend unit test coverage, 97% UI test coverage, and 369 end-to-end Docker tests.

## [3.0.1.2] - 2026-10-15

### Added

- **Backup now carries the Trakt sourcing flag.** Export and import round-trip "Enable Trakt discovery" verbatim, so the choice survives a move to a fresh installation. Backups from before the flag existed restore it as off, matching the default.
- **Trakt sourcing toggle auto-saves.** The checkbox saves instantly with an inline confirmation, like the Discovery access toggle. Rapid on/off toggles are coalesced into a single save so overlapping saves can no longer persist out of order.

### Fixed

- **Discovery background work respects its master switch.** Seerr discovery generation and the Trakt refresh no longer run while Discovery user access is off. Stored choices are preserved, so re-enabling Discovery resumes both without reconfiguration.
- **The Trakt checkbox only appears when it applies.** It is shown only with Discovery access on and the official Trakt plugin detected, instead of sitting inert on the page.
- **Unsaved-changes tracking no longer cries wolf.** The baseline snapshot is re-taken after the async plugin probe (unless you already edited), and edits register synchronously, so leaving the tab no longer reports phantom unsaved changes and can no longer swallow a fresh edit.
- **Greyed-out settings are truly inert.** Seerr task-mode and retention inputs are now disabled (not just dimmed), so keyboard focus cannot reach them, and greyed sections report correctly to screen readers.

### Changed

- **DryRun warms discovery caches without persisting.** Seerr generation runs in DryRun as a preview (logged, nothing persisted) and the Trakt refresh warms its memory caches; the shared trending pool is left untouched so a later outage cannot leave users worse off. Deactivate still skips both entirely.

### Tests

- Tested by 6800 unit tests and 369 end-to-end tests.

## [3.0.1.1] - 2026-10-14

### Fixed

- **"Trakt for you" no longer stays empty while the other tabs are full.** Virtual stub library entries (real-looking files that carry a TMDb id but no media, created by some external request helpers) were treated as owned content and silently excluded every personal Trakt pick. A new `VirtualItemDetector` recognises them (Jellyfin virtual flag, empty path, or a path inside the host plugins directory, with no name/extension/size heuristics) and the discovery exclusion set ignores them, so personal recommendations come through. Real owned files still exclude their matching candidate.
- **An empty personal result is no longer sticky on the client.** The Discovery sidebar cached a null or empty Trakt result indefinitely, so a result the server produced moments later stayed hidden. Empty results are now kept only briefly (mirroring the server), so a genuine first result appears on the next open.
- **A rate-limited or unreachable Trakt is backed off, not hammered.** A failed personal fetch now backs off (honouring the server's `Retry-After` when present, otherwise ~5 minutes) instead of being re-hit on every tab load; a legitimately empty result backs off only briefly to absorb duplicate loads.

### Changed

- **Concurrent personal fetches for one user are coalesced.** The same account open on two devices now shares a single live Trakt fetch instead of each firing its own.
- **The Trakt personal tab is hidden for unlinked users.** An unlinked user no longer sees a "Trakt for you" tab that only renders a not-linked message; it appears once linked. "Trakt trending" (no login required) is always available.
- **Discovery stages are logged for diagnosis.** The first time a user's personal result comes back empty it is explained in a single plugin-log line (fetched vs final counts, elapsed time, and reason) at Info; staying empty logs at Debug so opening the tab repeatedly does not spam the log, and per-stage counts and the exclusion-set size are available at Debug so an ownership collapse is distinguishable from an empty fetch or an enrichment drop.

### Tests

- Tested by 6779 unit tests and 369 end-to-end tests.

### Special Thanks

- Special thanks to [@TheColin21](https://github.com/TheColin21) for finding and reporting the empty "Trakt for you" issue and for debugging it together ❤️

## [3.0.1.0] - 2026-10-13

### Added

- **Trakt discovery through the official Trakt plugin (no second app).** On a free Trakt account only one connected app is allowed per account, so the Helper sources each user's personal recommendations by reading the official Jellyfin Trakt plugin's existing per-user token (strictly read-only. It never refreshes or writes the token back) and calling Trakt under the official plugin's app, so Trakt only ever sees one app. The Helper has no own Trakt app: without the official plugin there is nothing to source from. A new "Enable Trakt discovery" switch (shown only while the official plugin is detected) is the admin's global off-switch: when off, the Helper sources no Trakt recommendations even while the official plugin is installed.
- **Secrets encrypted at rest with Data Protection.** All stored credentials (Seerr and Arr API keys, migrated transparently) are now encrypted on disk via ASP.NET Core Data Protection with a data-path keyring, never written or logged in plain text. Backups keep secrets portable and re-encrypt them on restore; the on-the-wire mask behavior is unchanged.
- **Optional TLS certificate bypass per Arr instance.** Radarr/Sonarr servers behind a reverse proxy with a private CA, self-signed, or IP certificate can now connect: each instance has a "Skip certificate validation" checkbox in Settings. It applies to connection tests, library comparison, and discovery exclusions; validation stays enabled everywhere else, failed tests name the certificate cause in the server log, and a warning is logged whenever a test runs with validation disabled.
- **Reorder the Codecs tab cards.** The donut cards on the Codecs tab can now be rearranged to taste by dragging a card's header handle (long-press on touch, with edge auto-scroll), or by keyboard (focus a handle, Enter to grab, arrow keys to move, Enter to drop, Escape to cancel). The chosen order saves instantly and survives a refresh, a restart, and a plugin update, and is carried in backup export/import.

### Fixed

- **Discovery custom tab no longer goes blank on Jellyfin 12.** Navigating away from the Seerr Discovery tab and back could leave it empty on the Jellyfin 12 Modern layout. It now renders reliably every time, with no blank frame.
- **Sidebar "Seerr Discovery" link opens the tab on the Modern layout.** The sidebar link could fail to open the tab on Jellyfin 12 (both the top header and the narrow-screen menu); it now opens correctly there, while the classic 10.x layout keeps working.
- **Clearer Arr connection-test error after a URL change.** Testing an Arr instance whose URL was edited since its key was saved left the key field holding the hidden placeholder, which could not resolve to the stored key. The test now returns an actionable "re-enter the API key" message instead of a generic connection failure, and never forwards the placeholder upstream.
- **Recommendation playlists are always private.** Playlist sync now sets visibility explicitly instead of relying on the server default, so each user's recommendations stay visible to that user only.

### Security

- **Control-character injection rejected at the edge.** API keys (Arr instances), the log-viewer source filter, and backup-file credentials (Arr keys) are now rejected when they contain CR, LF, tab, or NUL. These characters carry no legitimate value and otherwise reach the outbound HTTP header layer (an uncaught 500) or enable log/response splitting in the admin UI. Now a clean client-input error instead.
- **UTF-7 responses neutralized.** Seerr/Arr HTTP responses declaring a `utf-7` charset are decoded as UTF-8 instead, closing a vector that can smuggle markup past downstream filters.
- **Backup restore warns on TLS bypass.** Restoring a backup that enables "skip certificate validation" (Seerr or any Arr instance) now surfaces an explicit warning, so an inherited insecure setting is a deliberate choice, not a silent one.

### Improved

- **Recommendations now follow completed franchises.** The per-user franchise preference no longer decays toward zero when the last watch is old: a franchise you have finished keeps a loyalty floor based on how many distinct entries you watched, so a brand-new entry in a series you completed years ago is surfaced again instead of being outranked by whatever you watched most recently. Scoring, ranking, and training are otherwise unchanged.
- **Recommendation explanations are concrete, not generic.** The "Why" line now names the signal that actually drove the pick: completing a collection ("More from the … collection", or how many entries you have explored), a franchise, a matched country, writer, tag, language, release era, or genuine crowd popularity ("Popular with other viewers", kept distinct from "Highly rated"). Franchise, collection and popularity became first-class explanation signals; the remaining signals surface a concrete anchor where one exists, and the generic "Recommended for you" now only appears when no signal truly applies. Discovery suggestions keep their own person/genre/trending/popularity reasons, now with an honest "Recommended for you" fallback instead of claiming "Popular and highly rated" for a title that is neither. This is display-only: scores, ranking, and the model are unchanged.

- **Discovery Tab instant, flash-free remounts.** The last results render immediately from an in-memory copy, so returning to the tab never shows a spinner. A silent background refetch swaps in newer suggestions in place once a scheduled run (or an out-of-band Seerr request reconcile) produces them, keeping the view fresh without a loading state.

### Tests

- **Unit: 6720 total.** Expanded hardening and safety coverage this release: SSRF-guard, secret-protector, backup-validator, and folder-browser path-traversal suites, plus performance suites for backup and growth-timeline aggregation, the reader for the official Trakt plugin (hardened XML parse, read-only token, User-Agent gate, presence-gated sourcing), the recommendation franchise-loyalty floor and anchored-explanation signals (local and discovery), and the Codecs card-order feature (canonical catalog normalization, config round-trip, the dedicated validate/PUT endpoint, and backup sanitize/validate/restore).
- **End-to-end: 368 tests.** The suite stages the real Custom Tabs and File Transformation plugins and drives the home-page Discovery tab through repeated navigation, and stages the official Jellyfin Trakt plugin with a seeded per-user token to prove the Helper sources personal recommendations and trending through it (the mock Trakt server enforces the production User-Agent gate). A negative custom-tab spec proves the Discovery panel stays unpopulated when user access is disabled. A new codec card-order spec drives the dedicated endpoint end to end: permutation persistence, partial-order backfill, empty→canonical, 400s on unknown/duplicate ids, and a backup export/import round-trip of the order. (Authoritative count: `cd test/e2e && npx playwright test --list`.)

### Special Thanks

- Special thanks to [@TheColin21](https://github.com/TheColin21) for testing and donation ❤️
- Special thanks to Daniel for his donation ❤️
- Special thanks to [@baervers23](https://github.com/baervers23) for great input and ideas ❤️

## [3.0.0.4] - 2026-09-26

### Added

- **File counts below every Per-Library Breakdown value.** Each size cell now shows how many files (or trickplay folders) stand behind the bytes, so a sparse library reads differently from a dense one at a glance.
- **Task settings explain themselves.** Every task dropdown in Settings now carries a short description of what the task does, behind an info button next to the task name that shows the text on hover and toggles it on tap. Available in all dashboard languages.
- **Overview shows Jellyfin-managed trickplay size.** The Trickplay Data card now lists the space used by trickplay images Jellyfin stores internally, on its own line below the alongside-media total, marked with an (internal) badge. Hovering the badge explains that internal images are excluded from cleanup. Without alongside data the internal total becomes the headline instead, and a zero figure renders no line at all. Per-library columns stay untouched, since internal images cannot be attributed to a library.

### Fixed

- **Boxset rows no longer link into the Library Explorer.** Boxset libraries are excluded from the Explorer scope, so the link opened an empty state; the row now renders as plain text.

### Improved

- **Compact log view on phones.** Below 700 px the log entries stack as cards instead of squeezing into a four-column table, so entries read without horizontal scrolling, nothing is hidden, and rows keep breathing room at the screen edges.
- **Roomier filter popovers on phones.** The Library Explorer's Add-filter sheet now uses nearly the full viewport width, giving dimension lists and option rows the same breathing room as the bitrate editor.

### Tests

- **Unit: 6219 total.**
- **End-to-end: 352 tests across 54 files.**

## [3.0.0.3] - 2026-09-24

### Added

- **Library Explorer in the Codecs tab.** A new collapsible search above the breakdown charts combines resolution, codecs, bitrate, dynamic range, audio and subtitle languages, watched users and media formats into one search, scoped to the libraries you pick in its multi-select. Options that would yield nothing under the other active filters are hidden automatically, dimensions without matches stay visible but greyed out, and multi-value dropdowns accept several audio languages, subtitle languages or users at once. The result header always shows every active filter, a Reset button clears the whole search, and results arrive as the familiar grouped file tree with Movies, TV Shows and other sections.
- **Explore links in the Overview.** Each library name and all four media stat cards (Movies, TV, Music, Books) jump to the Codecs tab and open the Explorer pre-filtered to that scope, so you can go from "how big is this library" to "what exactly is in it" in one click.
- **Other and Books columns in the Per-Library Breakdown.** The Overview table now shows an Other column per library for everything outside video, audio, subtitles, images and trickplay data (NFO files, text files and other sidecar files) plus a Books column whenever a book library exists, so every row now adds up exactly to its Total.
- **Negatable Explorer filters.** Every categorical filter now offers Includes and Excludes, so you can search for e.g. audio languages that are *not* German. Excluded picks show as `≠` pills and every count previews what stays instead of what matches.
- **Four new breakdowns in the Codecs tab.** Video Bitrate (7 tiers from `< 2` to `> 60 Mbps`), Audio Languages, Subtitle Languages and Watched each get their own chart with drill-down to the exact files. Watched breaks down by username plus Never watched, so you can see who watched what. The charts themselves stay static while you explore, so colors and percentages never shift under you.
- Added responsive, independently scrollable library result cards.
- Added consistent themed scrollbar styling across plugin panels and lists.

### Improved

- **Disabled users no longer skew results.** Plays from deactivated Jellyfin accounts used to linger in recommendations and watch statistics. They are now excluded from Smart Recommendations, watch history and the new Watched breakdown, matching what you see in Jellyfin itself.
- **Measured bitrates first, estimated as a fallback.** Each file is placed by the bitrate Jellyfin measured for its video stream. When a file has no per-stream bitrate, the average is estimated from its size and runtime, so almost every file lands in a real tier instead of Unknown.
- **Compact breakdown lists.** Long breakdowns start collapsed behind a Show-all toggle and Unknown always sorts last, so language facets with dozens of entries no longer stretch the card.
- Improved compact layouts for mobile controls.

### Tests

- **Unit: 6169 total.**
- **End-to-end: 341 tests across 54 files.**

## [3.0.0.2] - 2026-09-14

### Fixed

- **Clearing the plugin log no longer flashes a false error.** The Clear button in the Log tab briefly turned red with "Failed to clear logs." even though the logs were cleared correctly; the buffer then emptied a moment later, which looked like a glitch. The button now confirms success immediately and refreshes the log view right away.
- **Save bar no longer crowds on small screens.** On phones the unsaved-changes label and the Save button shared one line, so longer translations such as the German "Nicht gespeichert" were cut off. On narrow screens the bar now stacks the centered status text above a full-width Save button.
- **Widescreen films are counted at their real resolution.** Cinemascope and other cropped-height masters (for example 1920x800 or 1920x1040) were listed one tier too low in the Codecs tab, showing up under 720p instead of 1080p. Resolution is now decided by whichever axis reaches a class, so a 1920-wide film counts as 1080p and a 3840-wide film as 4K, matching what these titles actually are.
- **Chart tooltips work reliably on touch.** On a phone or tablet, the first tap on the Trends growth chart or a Codecs breakdown ring could flash the tooltip and hide it again straight away. Tapping now shows and keeps the tooltip, and a second tap on the same Codecs ring segment closes it as before.
- **The save confirmation only appears after a real save.** Changing a setting and then setting it back to its original value briefly showed "All changes saved" even though nothing was saved. The confirmation now shows only after an actual save; reverting an edit simply clears the unsaved prompt.

### Improved

- **Genuine clear-log failures are now diagnosable.** If clearing really fails, the Log tab writes a structured diagnostic to the browser console with the HTTP status and error kind, alongside the visible red button feedback, so a real problem is never silent.
- **Resolution drill-down shows the real pixel size.** Opening a resolution in the Codecs tab now lists each file's exact dimensions next to its name, so you can see why a widescreen title sits in a given tier. The dimensions stay readable on both desktop and phones.

### Tests

- **Unit: 5535 total.**
- **End-to-end: 320 tests across 51 files.**

## [3.0.0.1] - 2026-09-09

### Added
- **Assign libraries to each Radarr/Sonarr instance.** When you run more than one instance of the same type, each can be tied to the libraries it actually manages, so the Arr tab compares an instance only against its own libraries.
- **Type-aware picker.** With two or more instances of a type, each gets a library picker in Settings that lists only the matching kind of library (movies for Radarr, TV for Sonarr).
- **Automatic by default.** Leave a picker empty and the plugin matches each instance to its libraries from the root folders it reports, so most setups need no configuration.
- **Kept across backups.** Assignments are included in backup and restore.

### Fixed
- **No more false "not in Radarr".** A 4K instance no longer flags every 1080p film as missing when several instances manage different libraries.

### Tests
- **End-to-end: 318 tests across 50 files.**
- **Unit: 5499 total.**

## [3.0.0.0] - 2026-09-08

A major release for Jellyfin 12. Smarter, fairer recommendations; a redesigned
dashboard; a big push on security and data-safety; and a brand-new end-to-end
test suite that runs the plugin inside a real Jellyfin server on every change.

### Breaking
- **Requires Jellyfin 12.0+.** v3.x will not install on Jellyfin 10.x. If you're still on 10.x, stay on v2.1.0.6 (served from the same plugin repository).
- **Recommendations retrain from scratch.** The recommendation model is a new, much larger design, so any model your server had already trained is discarded on upgrade and rebuilt automatically over the next scheduled runs. Your suggestions settle back in after the plugin has seen your library again. Technically the candidate vector grows to 38 features and the persisted weight schema version moves from 2 to 3, so existing `ml_weights.json`, `neural_weights.json` and `ensemble_state.json` are treated as incompatible and rebuilt.
- **A few API responses changed** (only relevant if you script against the plugin). Saving configuration now uses `PUT` instead of `POST`; the log level is set through its own endpoint rather than the settings save; and several endpoints return clearer status codes (a submitted request now reports "created", clearing logs reports "no content", a failed integration test reports a gateway error instead of a fake success, and the user-activity endpoints report "unavailable" until the scheduled task has built their data). The growth-timeline export field `totalFilesScanned` is now `totalDirectoriesScanned`.
- **Growth timeline storage is now daily-only.** The historic `granularity` field no longer emits `quarterly`, and the server discards any stored coarse timeline (`weekly`/`monthly`/`yearly`/`quarterly`) on upgrade and rebuilds it from the baseline as a dense daily series. Downgrading or restoring a coarse-grained backup will therefore appear as data loss until the next scan repopulates the daily history.

### Added
- **Books in your library overview.** If you keep an eBook (Book) library, its size and file count now show up alongside movies, TV and music on the Overview tab, and count towards your storage totals and growth over time. Book libraries are never touched by any cleanup task, so your collections stay exactly as they are.
- **Zoom and pan the storage-growth chart.** The Trends chart is now interactive: scroll to zoom (or pinch on touch), drag to pan (or swipe), and the timeline scale switches between day, week, month and year automatically as you zoom, with the size axis rescaling (TB/GB/MB) to whatever you're looking at. It opens at the same overview you saw before, so nothing changes until you start exploring. Growth history is now kept at daily resolution and never thinned out, so you can zoom right down to individual days years later.
- **Smarter recommendation engine.** The neural network behind your recommendations is much bigger now and uses dropout regularisation, so it learns your taste more reliably and generalises better beyond what you've already watched.
- **Seven new taste signals.** Recommendations now also learn from film franchises/collections (so you're offered the next entry in a series you've engaged with, even without a curated box set), country of origin (K-drama, Bollywood, European arthouse), collection- and folder-level themes, whether a series is finished vs. still running, the writers/creators behind what you watch, top-billed cast (a lead you love counts for more than a background face), and how rare a genre or studio is across your library (so niche tastes aren't drowned out by ubiquitous ones). Every one of these is optional per item: anything without the underlying metadata (e.g. a film with no franchise) simply doesn't contribute rather than skewing the result.

### Improved
- **Excluded libraries stay out of recommendations.** Any library you exclude is now respected by the recommendation engine on both sides: it no longer shapes your taste profile during training and never appears as a suggestion, so noise like home videos can't dilute your results. Discovery now also skips titles already in your Jellyfin library (not just the ones tracked by Radarr/Sonarr) and honours Seerr's own "already available" status. Something you've already watched won't come back as a suggestion even when it exists as a second, duplicate library entry, including a show you've only watched episodes of.
- **Better recommendations from day one.** Re-watching a favourite nudges the algorithm noticeably now. Actors and directors you love outrank cameo overlaps. Shows you actually finished shape your taste more than ones you dropped after two episodes. Box-set suggestions ("finish the trilogy") stay consistent between what you see and what the model learned from.
- **Recommendations are now trained per user.** Each user now gets their own recommendation model, trained only on their own watch history, so a very active account's taste can no longer drown out a lighter one's. The mix of rule-based, learned and neural signals is tuned individually: someone with little history leans on the safe rule-based scoring, and the heavier neural network only joins in, gradually, once a person has enough of their own history to justify it.
- **See each user's recommendation strategy at a glance.** The Discover tab now spells out, per user, how their suggestions are put together along with how many examples their model has learned from and whether it's still improving.
- **Fairer cold-start.** Brand-new users get community-blended suggestions (top-rated + trending + what the rest of the household watches) instead of pure recency, so the first list feels curated rather than random.
- **More diverse top picks.** Ranking now balances genre, studio and release era together, so no more ten near-identical superhero films in a row. Small recommendation lists no longer fill up with random exploration picks, and your list stays stable across a restart on the same day.
- **Fresh suggestions between nightly runs.** On-demand recommendations now notice newly added library items within about half an hour, instead of waiting for the next scheduled run.
- **Faster on big libraries.** Watch-history and recommendation scans use Jellyfin 12's batch APIs, and the Discovery credits lookup now runs several calls at once (with a per-call timeout), cutting worst-case time dramatically.
- **Cleaner Settings page.** Reorganised into clear cards (General, Tasks & Trash, Integrations, Backup) with a sticky save bar and an unsaved-changes indicator, so nothing gets lost.
- **Health tab in tidy cards.** Library health checks and trash contents each live in their own card.
- **Arr tab redesigned.** Each Arr type (Radarr, Sonarr) now has a single dropdown to pick which instance to compare, with a live "reachable" indicator right on the dropdown (green tick, red cross, or a spinner while checking). Fewer buttons, no layout jumping, and you see at a glance whether the selected instance is online.
- **Better on phones.** Health, Arr and Settings shrink their padding on small screens and keep long names and paths from breaking the layout.
- **Sturdier saves.** Configuration, cache and model files now write atomically and retry automatically, so a passing antivirus or indexer scan can no longer cause a rare "lost save". Hand-edited config values that are out of range are gently corrected and reported as a startup warning instead of silently breaking things.

### Security
- **API keys never leave the server in plain text.** Saved keys (Seerr, Radarr, Sonarr) are masked everywhere they'd otherwise be sent to the browser, and saving without changing a field keeps the stored key untouched.
- **Safer backups.** Backup downloads leave API keys out by default and flag when a file does contain secrets, so you know to keep it private. Importing a backup that replaces a key is recorded in the plugin log.
- **Cleanup can never escape your libraries.** Trash, delete, relocate and link-repair now refuse system locations (like `/config`, `/etc`, `C:\Windows`), stay strictly inside your configured libraries (even when libraries are nested), and reject path-traversal tricks. Link repair also refuses to point at unsafe targets.
- **Blocked server-probing and injection tricks.** Connection tests only accept normal web addresses (no probing internal services), API keys with hidden control characters are rejected, and the dashboard escapes text so a crafted library or file name can't inject content into the page.
- **Guards against abuse and corruption.** Discovery requests and timeline recomputes are rate-limited, and corrupted or oversized data files are rejected on load instead of crashing the plugin.

### Fixed
- **Recommendations no longer silently drift.** Several subtle mismatches where training and live scoring used slightly different signals (weekend detection, popularity, box-set progression, series handling, discovery feedback) are fixed, so your recommendations are scored on exactly what they were trained on.
- **Trash and cleanup are safer.** A retention of 0 now truly turns purging off; trashing a shortcut removes only the shortcut, never the file it points to; shortcut detection is fixed on Windows (and no longer trips over OneDrive/cloud placeholders); and very deep folder trees no longer risk a crash during scanning.
- **More accurate library stats.** Audio files are no longer mistaken for orphaned metadata, sidecar subtitles are recognised, very large libraries no longer overflow their counters, and growth totals can't go negative.
- **Safer Seerr cleanup.** It never deletes requests whose content is already available, stops early if the request list couldn't be fully read (rather than acting on a partial view), and won't run away on a huge or misbehaving server.
- **More reliable backup restore.** Restore is lock-guarded and writes history data before configuration, an age of 0 is honoured, and only normal web addresses are accepted.

### Tests
- **New end-to-end test suite.** Alongside the unit tests, the plugin now runs inside a real Jellyfin 12 server (in a throwaway container, with stand-in Radarr/Sonarr/Jellyseerr services) and is exercised the way a real user would: changing settings, running each cleanup mode, importing/exporting a backup, and clicking through every dashboard tab. It also deliberately throws bad and hostile input at the plugin and uses "canary" files to prove that cleanup never deletes or touches anything outside your libraries, and that every admin-only action stays locked to admins. **309 tests across 48 files**, running automatically on every change plus a nightly full run.
- **Unit tests: 5458 total** Including full coverage of the typed API responses.

---

## [2.1.0.6] - 2026-07-20

### Added
- **`GET /JellyfinHelper/Ping` Liveness Endpoint** - A minimal, dependency-free endpoint that returns `{ ok: true, plugin: "JellyfinHelper", version: "..." }`. The UI calls this endpoint automatically after a failed configuration save to distinguish "backend unreachable" (Ping also fails - infrastructure issue) from "backend reachable, payload rejected" (Ping succeeds - server-side validation rejected the request). Uses the same `RequiresElevation` authorization policy as the other admin endpoints so a successful ping is a genuine end-to-end proof.

### Fixed
- **Silent 400 Bad Request on Config Save** - When ASP.NET Core rejected a configuration save due to model-binding errors (e.g. a numeric field arriving as `null` because of a blank UI input, or an enum receiving an unknown string), the error was returned as a plain HTTP 400 with no matching entry in the plugin log. Administrators saw only "Failed to save settings." in the UI and had no server-side trace to debug against. `ConfigurationController.UpdateConfigurationAsync` now inspects `ModelState` before running its own validator and writes a `WARN` entry to the plugin log with the exact field names and their error messages. Validator-level rejections are also logged for symmetry.
- **Frontend Save Failure Diagnostics** - The `doSaveSettings` error handler previously showed a generic "Failed to save settings." toast for every failure mode (network drop, proxy blocking, WAF rejection, our own 400 with a JSON `message`, unauthorized). It now classifies the error via a new `describeApiError()` helper into `network / proxy / server / unauthorized / notfound / unknown` buckets, prefers the server-provided `message` field when present, and falls back to a status-code-specific i18n string otherwise. A structured `console.error` line with status, kind, and a 200-char response snippet is emitted so users can copy the diagnostic straight into a GitHub issue.
- **Automatic Backend Reachability Probe** - After a network / proxy / server class failure the frontend automatically fires `GET /JellyfinHelper/Ping` in the background. A `console.info` line confirms "Backend reachable, POST rejected" when Ping succeeds, or a `console.warn` states "Backend path blocked - reverse proxy / WAF / firewall" when Ping also fails. Purely diagnostic - never blocks a user-visible flow.

### Improved
- **API Error Utility** - New `describeApiError(err)` function in `Shared.js` extracts HTTP status, status text, body snippet, and a coarse-grained error kind from ApiClient.ajax rejections. The default error handler (`_apiDefaultError`) now uses it to log structured diagnostics for every failing GET/POST/PUT/DELETE call across the plugin, not just the save handler.

### i18n
- Added three new UI strings (`settingsErrorNetwork`, `settingsErrorProxy`, `settingsErrorUnauthorized`) in all 8 supported languages (en, de, fr, es, pt, zh, tr, sv).

### Tests
- Total: **2325 tests** (`PingControllerTests`, `ConfigurationControllerTests.UpdateConfiguration_ModelStateInvalid_LogsWarningAndReturns400`, `ConfigurationControllerTests.UpdateConfiguration_ValidatorRejects_LogsWarning`).

---

## [2.1.0.5] - 2026-05-26

### Fixed
- **Symlink / Junction Infinite Recursion** - `GrowthTimelineService.GetDirectorySize()` now skips any subdirectory carrying `FileAttributes.ReparsePoint` (symlinks and NTFS junction points on Windows, symlinks on Linux/macOS). Previously a circular directory structure (A → B → A) caused unbounded recursion and a `StackOverflowException`.
- **Trash Path Length Overflow** - `TrashService.ResolveCollision()` now enforces the OS path-length limit on every returned path (259 chars on Windows, 4 095 on Linux). Long directory names were never truncated before, causing an `IOException` when the combined timestamp prefix + original name exceeded `MAX_PATH`.

### Added
- **Swedish Language (sv)** - Full Swedish translation with 352 localized strings, available in the dashboard language selector as "Svenska".

### Changed
- **Minimum Jellyfin Version** - Raised to **10.11.10** (NuGet `Jellyfin.Controller 10.11.10`, `Jellyfin.Model 10.11.10`).
- **Excluded Libraries Widget** - The library exclusion setting now uses a multi-select dropdown with checkboxes instead of a free-text input, providing a clearer overview and preventing typos.

### Improved
- **Trash Folder Path Browser** - Integrated an interactive folder browser dialog for the trash path setting, allowing admins to visually navigate the filesystem and select the target directory instead of typing paths manually.
- **Trash Path Change Dialog** - When the trash folder path is changed while trash is enabled, a dialog prompts the admin to either move existing trash content to the new location or delete it and start fresh. This prevents orphaned trash folders from accumulating on disk. The dialog appears consistently across all three save paths (Save button, auto-save, and unsaved-changes prompt).

### Removed
- **Include Libraries Setting** - Removed the redundant "Include Libraries" configuration option. The existing "Excluded Libraries" setting already provides the same functionality in a more intuitive way (exclude = everything else is included).

### Tests
- Total: **2318 tests** (`GrowthTimelineSymlinkTests`, `TrashServicePathLengthTests`).

---

## [2.1.0.4] - 2026-05-24

### Fixed
- **IUserManager API Upgrade** - Upgraded from deprecated `IUserManager.Users` property (removed in Jellyfin 10.11.8) to the stable `IUserManager.GetUsers()` method (10.11.9+ API). Resolves `MissingMethodException: Method not found 'IUserManager.get_Users()'` on all Jellyfin 10.11.8+ installations. Zero reflection - direct compile-time API call. Also fixed the same issue in `UserActivityInsightsService.BuildActivityReport()`.
- **Trickplay Trash Re-Trashing Loop** - Fixed a critical bug where `CleanTrickplayTask` would recursively scan into the trash folder, re-detect previously trashed `.trickplay` directories as orphans, and move them to trash again on every scheduled run. Each cycle prepended a new timestamp prefix (`yyyyMMdd-HHmmss_`) to the folder name, eventually exceeding the OS path length limit (PATH_MAX) and causing an `IOException`. The task now excludes the configured trash folder (including custom paths) from its directory scan. A defense-in-depth guard in `TrashService.MoveToTrash()` additionally rejects any source path that already resides inside the trash folder.

### Changed
- **Minimum Jellyfin Version** - Raised to **10.11.9** (NuGet `Jellyfin.Controller 10.11.9`). The deprecated `Users` property was removed in 10.11.8; `GetUsers()` stabilized in 10.11.9.

### Tests
- Total: **2219 tests** (`CleanTrickplayTrashExclusionTests`, `TrashServiceGuardTests`, `WatchHistoryCompatTests`).

---

## [2.1.0.3] - 2026-05-21

### Added
- **Discovery External Links** - Flipping a discovery card now shows TMDB and Seerr deep links on the back side (above the description). Links open the system browser on mobile to avoid WebView navigation issues. A new backend endpoint (`GET /JellyfinHelper/Discovery/My/ExternalLinks`) provides the configured Seerr base URL to the frontend.

### Fixed
- **Discovery Request Submission** - Fixed 400 Bad Request when submitting discovery requests on Seerr instances where the first configured Radarr/Sonarr server has ID 0. The DTO validation now correctly accepts 0-based server and profile IDs used by Seerr.
- **Quality Profile Popup** - Fixed duplicate quality profiles appearing in the selection popup for users with advanced permissions when multiple root folders are configured on the same server. Profiles are now deduplicated by ID before being served to the frontend.
- **Discovery Sidebar Visibility** - The "Discover New Content" sidebar navigation item is now only shown when Discovery is active and has recommendations. When `DiscoveryUserAccessEnabled` is disabled or the recommendation task is deactivated/dry-run, the sidebar item is no longer injected.
- **Watch History Collection** - Added graceful error handling for `MissingMethodException` when the plugin encounters an incompatible Jellyfin runtime. A concise warning with exact incompatibility details is logged instead of crashing the scheduled task.

### Tests
- Total: **2206 tests**.

---

## [2.1.0.2] - 2026-05-18

### Improved
- **Discovery Sidebar Navigation** - The tab layout can show more than 5 recommendations in one row now. Automatically reloading next recommendation after one was dismissed or requested.

---

## [2.1.0.1] - 2026-05-18

### Fixed
- **Discovery Sidebar Navigation** - The sidebar "Seerr Discovery" link now finds the Discovery tab dynamically by its container's `data-index` attribute, regardless of the user-configured tab name. Previously, it relied on an exact text match against the i18n title, which failed when users named their Custom Tab differently (e.g. "Discover" instead of "Seerr Discovery"). Also added fallback navigation to the home page when clicked from a non-home route.

---

## [2.1.0.0] - 2026-05-09

### Added
- **Seerr Discovery** - Personalized content discovery via Overseerr/Jellyseerr. Scores TMDb candidates per user using the ensemble ML strategy, suggests not-yet-in-library media with one-click request submission, parental rating enforcement, language-based discovery, and automatic Arr library exclusion. Displayed in the Discover tab and optionally on the Jellyfin home screen.
- **Discovery Custom Tab & Sidebar** - Discovery recommendations can be rendered directly on the Jellyfin home page via the Custom Tab plugin (poster flip-cards, score bars, instant request buttons). A sidebar navigation link provides quick access.
- **File Transformation Support** - Script injection into Jellyfin's `index.html` uses the File Transformation plugin when available (Docker-compatible, no filesystem write). Falls back to direct file modification otherwise.
- **User Discovery API** - Authenticated users can view their own recommendations and submit requests via their linked Seerr account (`/JellyfinHelper/Discovery/My`).
- **Admin Discovery API** - Endpoints for viewing all user results, listing Seerr users, querying Radarr/Sonarr service info, and submitting requests with server/profile overrides (`/JellyfinHelper/Discovery`).
- **Seerr User Mapping** - Jellyfin user IDs are automatically resolved to Seerr user IDs so requests appear under the correct account.
- **Discovery User Access Toggle** - New `DiscoveryUserAccessEnabled` setting allows admins to control whether regular users can access Discovery.
- **Discovery Feedback Loop for ML Training** - User interactions with Discovery recommendations (shown, dismissed, requested, watched) are persisted as training data. The recommendation engine uses this feedback in Phase 4 of training: items that were requested and later watched produce strong positive signals, dismissed items produce negative signals, and merely shown items serve as weak negatives - continuously improving recommendation quality over time.

### Tests
- Total: **2190 tests**.

---

## [2.0.0.3] - 2026-05-08

### Refactored
- **Arr Settings** - Settings now use instance-based Radarr/Sonarr configuration; legacy single-instance fields removed. Language and plugin log level persist across saves. ARR instance resolution returns explicit instance lists only.

### Added
- **Recommendation Metadata** - Recommendations include audio language metadata and item creation dates; watched/exclusion now uses "meaningful interaction" predicates.
- **New Scoring Signals** - `SubtitleLanguageAffinity` and `CollectionProgressionBoost` added to the 31-feature candidate vector, boosting recommendations where subtitle language preferences and box-set progression are strong signals.

### Improved
- **Scoring & Training** - Centralized popularity scoring, richer training feature construction, series aggregation, and weight schema version bumped. A/B testing cohort infrastructure with deterministic user bucketing and adaptive sigmoid midpoint calibration via cohort watch-rate feedback.
- **NeuralScoringStrategy** – Upgraded MLP architecture from 3 to 4 hidden layers (31→48→24→12→6→1, ~3,097 parameters). Deeper representation captures more complex feature interactions while keeping inference lightweight.

### Tests
- Total: **2124 tests**.

---

## [2.0.0.2] - 2026-05-02

### Changed
- **Material Symbols** - Replaced all decorative emojis with Material Symbols font icons for consistent cross-platform rendering.
- **Dash cleanup** - Standardized dash punctuation across all files.

### Fixed
- **CleanOrphanedSubtitlesTask** - Improved subtitle filename parsing to avoid false deletions.

---

## [2.0.0.1] - 2026-04-28

### Improved
- **Discover Tab** - Recommendations and Watch Activity sections are now collapsible (default: collapsed). Both use the same toggle pattern for consistent UX.
- **User Switch UX** - Collapsible state (open/closed) is preserved when switching between users in the Discover tab. Content updates in-place without forcing re-open.

---

## [2.0.0.0] - 2026-04-27

### Added
- **Discover Tab** - New 8th dashboard tab "Discover" combining ML-powered smart recommendations and user activity insights in a single view. Includes `Recommendations.js`, `Recommendations.css` frontend modules with user selector, recommendation cards, activity summaries, and genre distribution charts.
- **Smart Recommendation Engine** - ML-based per-user recommendation system (`Services/Recommendation/`) with four-tier scoring architecture:
  - `HeuristicScoringStrategy` - rule-based weighted scoring.
  - `LearnedScoringStrategy` - gradient-descent ML with Z-score standardization.
  - `NeuralScoringStrategy` - three-hidden-layer MLP (29→32→16→8→1, 1633 params).
  - `EnsembleScoringStrategy` - adaptive 3-way blend (Heuristic + Learned + Neural).
- **Playlist Sync** - Optional feature to sync recommendations to Jellyfin playlists (`IRecommendationPlaylistService`) with intelligent naming, creation, updating, and cleanup of recommendation playlists. Sync can be triggered automatically after generation or manually via API.
- **User Watch Profiles** - `WatchHistoryService` analyzes user watch history to build detailed watch profiles (`UserWatchProfile`) with genre/studio/people affinity scores, completion ratio distributions, time-based activity patterns, and favorites detection. These profiles feed into the recommendation engine for personalized scoring and are displayed as insights in the Discover tab.
- **Tests** - New test classes: `RecommendationControllerTests`, `UserActivityControllerTests`, `RecommendationEngineTests`, `WatchHistoryServiceTests`, `ScoringStrategyTests`, `NeuralScoringStrategyTests`, `ScoreExplanationTests`, `TrainingExampleTests`, `RankingMetricsTests`, `RecommendationCacheServiceTests`, `RecommendationDtoTests`, `UserActivityCacheServiceTests`, `UserActivityInsightsServiceTests`. `RecommendationPlaylistServiceTests` (8 tests), `RecommendationsTaskTests` (3 playlist-sync tests). Includes concurrency tests (parallel `Score()` + `Train()`), three-hidden-layer architecture tests, k-fold constant verification, ranking evaluation metric tests (Precision@K, Recall@K, NDCG@K), and genre exposure feature tests (underexposure, dominance, affinity gap, edge cases). Total: **2093 tests**.

### Changed
- **8-Tab Dashboard** - Dashboard expanded from 7 to up to 8 tabs: Overview, Codecs, Health, Trends, **Discover**, Settings, Arr, Logs (Discover tab is only visible when Recommendations is set to Dry Run or Activate).
- **HelperCleanupTask** - Extended to run recommendation generation and user activity aggregation alongside existing cleanup tasks.
- **Documentation** - Updated README.md, CONTRIBUTING.md, manifest.json, build.yaml, and CHANGELOG.md for the new Discover tab and all associated features.

### Fixed
- **Trends Tab** - "Largest" and "Recent" sections in the Trends tab were displaying the total size of the library in the tree view instead of the sum of the displayed objects.
- **Trends Tab** - The "Largest" section in the Trends tab was showing first shows instead of movies - now correctly shows movies first.
- **Plugin Log** - More precise logs when trash is enabled.
- **Plugin Uninstall** - Uninstalling the plugin did not remove the plugin's data files, which could lead to stale data if the plugin was reinstalled later. Now all plugin-related data files and recommendation playlists are cleaned up on uninstallation.
---

## [1.2.1.0] - 2026-04-20

### Added
- **Library Insights** - New "Insights" section in the Trends tab showing the largest media directories and recently added/changed items (last 30 days). Includes summary cards with expandable tree views grouped by library, type badges, and change indicators. New backend service (`ILibraryInsightsService`, `LibraryInsightsService`) with filesystem scanning, new API endpoint (`GET /JellyfinHelper/LibraryInsights`) with 15-minute in-memory caching, and new data models (`LibraryInsightEntry`, `LibraryInsightsResult`).
- **Dynamic Range Mock Data** - Added dynamic range mock data (`DynamicRanges`, `DynamicRangeSizes`, `DynamicRangePaths`) to the live demo for Movies and TV Shows libraries.
- **Library Insights Mock Data** - Added library insights mock data and API route to the live demo.

### Changed
- **Statistics Refactored to MediaStream** - Video codecs, resolutions, and dynamic range are now extracted from Jellyfin `MediaStream` metadata, while audio codec detection is `MediaStream`-first with filename/extension fallback where metadata is missing. Supports differentiated audio codecs (TrueHD Atmos, DTS-X, DTS-HD MA, EAC3 Atmos, etc.).
- **Dynamic Range Detection** - New per-library dynamic range statistics (`HDR10`, `HDR10+`, `Dolby Vision`, `HLG`, `SDR`) with `VideoRangeType` → `VideoRange` fallback chain.
- **Resolution Classification** - Extended to 8K, 4K, 1440p, 1080p, 720p, 576p, 480p, SD with width+height-based classification.
- **Donut Chart Enhancements** - Added dynamic range donut chart, improved codec icon mapping, animation support for all donut charts.
- **Documentation** - Updated CONTRIBUTING.md and README.md to reflect MediaStream-based extraction, dynamic range feature, and library insights.

### Fixed
- **Performance** - Video streams cached per-item to avoid redundant `GetMediaStreams()` calls during statistics scan.

---

## [1.2.0.0] - 2026-04-16

### Added
- **Seerr Cleanup Task** - New scheduled task (`SeerrCleanupTask`) to automatically clean up unavailable media requests from Overseerr/Jellyseerr. New `Services/Seerr/` domain with `ISeerrIntegrationService`, `SeerrIntegrationService`, and Seerr DTOs. Added `Api/SeerrController.cs` for connection testing (`/JellyfinHelper/Seerr/Test`).
- **Unsaved Settings Alert** - The settings page now warns users before navigating away with unsaved changes (dirty-tracking via JSON snapshot comparison). Offers "Discard", "Save & Continue", or "Cancel" options.
- **Collapsible Arr Sections** - Radarr, Sonarr, and Seerr configuration sections are now collapsible with chevron animation, dynamic instance count display (checkmark / (n)), and full localization support.
- **Auto-Save Dropdowns** - Task mode selects (Trickplay, Empty Folders, Subtitles, Link Repair, Seerr) and the Language dropdown now auto-save on change with inline checkmark/cross indicator, eliminating the need to click "Save Settings" for quick changes.
- **Auto-Init Scan** - The Overview page now automatically triggers an initial media scan when no cached statistics are available, eliminating the need to manually click "Scan Libraries" on first visit. The scan button has been redesigned as a compact icon button with a spinning animation during scans.
- **Scroll Position Restore** - Language change and backup import now preserve the scroll position after UI rebuild, preventing the page from jumping to the top.

### Fixed
- **Plugin Logo** - Fixed `imagePath` in `meta.json` to use absolute `/config/plugins/` path matching Jellyfin's expected format.
- **meta.json Structure** - Replaced invalid `assembly` field with `assemblies: []`, added missing `changelog`, `timestamp`, and `imageUrl` fields.
- **meta.json Generation** - Switched from heredoc to `jq` for safe JSON generation (prevents broken JSON from special characters in changelog).

### Changed
- **4-Part Versioning** - All versions now use 4-part format (`x.x.x.x`) consistent with other Jellyfin plugins (e.g. Jellyfin Enhanced, Intro Skipper).
- **Link Repair** - Renamed "STRM Repair" task to "Link Repair". The task now scans for both broken `.strm` files and broken symlinks, repairing them by locating renamed/moved target files. Refactored `Services/Strm/` to `Services/Link/` with Strategy pattern (`ILinkHandler` → `StrmLinkHandler`, `SymlinkHandler`).
- **Configuration** - `StrmRepairTaskMode` renamed to `LinkRepairTaskMode`.
- **Scheduled Task** - `RepairStrmFilesTask` renamed to `RepairLinksTask`.
- **Save Workflow** - `doSaveSettings()` now supports a `quiet` mode with `{ quiet: true, element: el }` options for auto-save (no button animation, inline indicator instead). Language change no longer triggers a full-page reload (`PluginPages/js/Main.js`).
- **Log Level Auto-Save** - Log level dropdown in the Logs tab now uses the shared `showAutoSaveIndicator()` function from `Shared.js` for consistent UX across all auto-save controls.
- **Documentation** - Updated CONTRIBUTING.md, README.md, manifest.json, and build.yaml to reflect Link Repair naming, symlink support, Seerr integration, and UI improvements.

---

## [1.1.0.0] - 2026-04-16

### Added
- **Trends UI Enhancements** - Improved CSS and JS for the Trends tab with better chart rendering and responsiveness.

### Changed
- **GrowthTimelineService Performance** - Optimized performance of timeline aggregation and bucketing logic.
- **BackupService Performance** - Optimized backup service methods for better efficiency.
- **Service Refactoring** - Refactored monolith `BackupService.cs` and `GrowthTimelineService.cs` into smaller, focused components (`TimelineAggregator`, `BackupSanitizer`).
- **Cross-Platform Compatibility** - Improved case handling in tests for cross-platform compatibility.
- **CI/CD** - Updated PR workflow, bumped `softprops/action-gh-release` from v2 to v3.
- **CONTRIBUTING.md** - Updated with new test count and fixture architecture details.

### Removed
- **Legacy History Cleanup** - Removed legacy history file cleanup method (preparation for this version).

---

## [1.0.9.0] - 2026-04-14

### Removed
- **Statistics History** - Removed legacy scan-based snapshot system (`StatisticsHistoryService`, `StatisticsSnapshot`), replaced entirely by the growth timeline. The `/Statistics/History` API endpoint has been removed.
- **Export Endpoints** - Removed `/Statistics/Export/Json` and `/Statistics/Export/Csv` API endpoints (data export is handled via Backup/Restore).
- **History in Backup** - Removed `StatisticsHistory` from backup data and `HistorySnapshotsRestored` from restore summary.

### Added
- **`StatisticsCacheService`** - New focused service replacing `StatisticsHistoryService`, responsible solely for caching the latest scan result to disk.
- **Legacy History File Cleanup** - `HelperCleanupTask` now automatically deletes the legacy `jellyfin-helper-statistics-history.json` file from previous versions.
- **Growth Timeline Interpolation** - Frontend now interpolates missing intermediate buckets between sparse data points for a continuous chart line with granularity-aware bucket advancement.
- **Growth Timeline Deduplication** - Backend deduplicates consecutive identical timeline data points for compact storage.
- **Backup & Restore in Demo** - Live demo (docs/) now includes the full Backup & Restore UI in the Settings tab.

### Changed
- **Backup Size Limit** - Client-side backup import size check reduced from 50 MB to 10 MB.
- **Growth Timeline Service** - Significantly expanded with deduplication logic, improved bucketing, and granularity validation.
- **i18n** - Updated all 7 language files with new/revised translation keys.
- **Test Count** - Updated to **957 tests** (removed export/history tests, added growth timeline deduplication and interpolation tests).

---

## [1.0.8.0] - 2026-04-12

### Added
- **Backup & Restore** - New backup/restore functionality to export and import plugin configuration and historical data as JSON.
- **Growth Timeline** - New growth timeline visualization displaying cumulative media growth over time with granular bucketing (daily/weekly/monthly/quarterly/yearly).

### Changed
- **Project Restructure** - Reorganized project structure for better maintainability and modularity.
- **TrendChart Enhancements** - Improved scaling, labels, and mobile responsiveness for the trend chart visualization.
- **Download Buttons Relocated** - JSON/CSV download buttons moved for better UX placement.
- **Responsive Data Tree** - Data tree component made responsive for touch devices.

### Fixed
- **Jellyfin Compatibility** - Fixed bug preventing plugin usage on Jellyfin versions below 10.11.8 by downgrading Jellyfin.Controller and Jellyfin.Model package versions to 10.11.0.

---

## [1.0.7.0] - 2026-04-12

### Added
- **Plugin Log Viewer** - New **Logs** tab in the dashboard providing real-time access to plugin-specific log entries with level filtering (DEBUG/INFO/WARN/ERROR), source component filtering, auto-refresh (10s), download as `.log` file, and clear with confirmation dialog.
- **Log API Endpoints** - `GET /Logs` (with `?limit`, `?minLevel`, `?source` query params), `GET /Logs/Download`, `DELETE /Logs`.
- **Log Level Persistence** - Selected log level is persisted to the plugin configuration (`PluginLogLevel`) and restored on page load.
- **Enhanced Backend Logging** - `MediaStatisticsService` now logs scan start/end summaries, per-library file counts, and detailed breakdowns at DEBUG level.
- **Dedicated Per-Tab CSS Modules** - Each tab now has its own CSS file: `Overview.css`, `Codecs.css`, `Health.css`, `Trends.css`, `Settings.css`, `ArrIntegration.css`, `Logs.css`.

### Changed
- **7-Tab Dashboard** - Dashboard expanded from 6 to 7 tabs with the addition of the Logs tab.
- **Log Level Moved to Logs Tab** - The log level dropdown was removed from the Settings tab and is now exclusively in the Logs tab for direct context.
- **README** - Updated to reflect 7-tab dashboard, new Logs feature section, 3 new API endpoints, Plugin Log Level configuration option, complete folder structure with all CSS/JS modules, and updated test count.
- **Test Count** - Increased from 669 to **737 tests** with new `LogsHtmlTests` (68 tests) covering all Logs tab UI elements, API calls, i18n keys, auto-refresh, download mechanism, and log level persistence.

---

## [1.0.6.0] - 2026-04-11

### Fixed
- **Trash exclusion in statistics** - Trash folders are now explicitly excluded from media statistics calculations to avoid distorted results.
- **TV show metadata false positives** - Fixed a bug where empty metadata directories of TV shows were incorrectly marked as orphaned.
- **Trash dialog in UI** - Fix for the confirmation dialog when disabling the trash, which was not showing under certain conditions.

---

## [1.0.5.0] - 2026-04-11

### Added
- **Multi-Instance Arr Support** - Up to 3 Radarr and 3 Sonarr instances simultaneously (e.g. "Radarr 4K", "Radarr Anime") with per-instance comparison and merged views. Automatic migration from legacy single-instance configuration.
- **Arr Connection Test** - New `/Arr/TestConnection` endpoint with a test button in the Settings UI to validate URL + API key before saving.
- **Persisted Latest Scan Result** - Statistics are now persisted to disk via `StatisticsHistoryService.SaveLatestResult()` and loaded on dashboard open via `/Statistics/Latest` without requiring a new scan. Results survive server restarts.
- **Post-Cleanup Statistics Scan** - After each `HelperCleanupTask` run, a statistics scan is automatically executed and persisted.
- **Embedded Subtitle Detection** - Health check "Videos without subtitles" now considers embedded subtitle streams (via Jellyfin's `MediaStream` data), not just external `.srt` files.
- **Video vs Music Audio Codecs** - Audio codec analysis is now split into two categories: codecs parsed from video filenames (`VideoAudioCodecs`) and codecs from music files (`MusicAudioCodecs`) with extension-based fallback.
- **Codec File Path Tracking** - Each codec, container format, and resolution entry now tracks individual file paths (`VideoCodecPaths`, `VideoAudioCodecPaths`, `MusicAudioCodecPaths`, `ContainerFormatPaths`, `ResolutionPaths`) for drill-down inspection in the UI.
- **Trash Contents Detail API** - New `/Trash/Contents` endpoint returning per-library trash items with original name, size, trashed date, and expected purge date. New `/Trash/Folders` GET/DELETE endpoints for trash folder management.
- **Trash Disable Dialog** - When unchecking "Use Trash" in Settings, a dialog shows which trash folders exist and offers to delete them.
- **Other File Tracking** - Statistics now track unrecognized/other files (`OtherSize`, `OtherFileCount`) per library.
- **6-Tab Dashboard** - Refactored into modular tabs: Overview, Codecs, Health, Trends, Settings, Arr Integration.
- **Modular CSS/JS Build** - New `ComposeConfigPage` MSBuild task that concatenates separate CSS and JS modules into the final `configPage.html` at build time. Each tab has its own `.css` and `.js` file.
- **XSS Protection** - HTML escaping in badge rendering and configuration page inputs.
- **Boxset/Collection Skipping** - Health checks automatically skip boxset/collection libraries.

### Changed
- **Dashboard Architecture** - Migrated from monolithic config page to modular 6-tab architecture with shared utilities (`Shared.js`, `Shared.css`).
- **README** - Comprehensive rewrite reflecting all new features, API endpoints, configuration options, and architecture.
- **Test Count** - Increased from 315 to **572 tests** covering multi-instance Arr, connection testing, persisted statistics, embedded subtitles, codec path tracking, trash contents, modular build, and all new UI features.

---

## [1.0.4.0] - 2026-04-10

### Added
- **STRM File Repair** - New task that detects and repairs broken `.strm` files whose referenced media file has been renamed or moved. Searches the parent directory for a matching media file and updates the path. URL-based `.strm` files are left untouched.
- **TaskMode System** - Unified `TaskMode` enum (`Activate`, `DryRun`, `Deactivate`) replaces the previous individual boolean flags (`DryRunTrickplay`, `EnableSubtitleCleaner`, etc.). Each cleanup/repair task can now be independently configured.
- **Master HelperCleanupTask** - A single orchestrating `IScheduledTask` that runs all sub-tasks (Trickplay, Empty Folders, Orphaned Subtitles, STRM Repair) sequentially, respecting each task's configured mode. Replaces the previous separate scheduled tasks.
- **Config Migration** - Automatic one-time migration from legacy boolean flags to the new `TaskMode` values via `ConfigVersion`.

### Fixed
- **ConfigVersion Not Preserved** - `UpdateConfiguration` in the API controller now preserves `ConfigVersion` from the current config, preventing the legacy migration from re-running after every settings save.
- **DI Resolution** - Removed `System.IO.Abstractions.IFileSystem` from `HelperCleanupTask` constructor (not registered in Jellyfin's DI container). Now instantiated directly in `RunStrmRepair()`.

### Changed
- **README** - Updated to reflect new STRM Repair feature, TaskMode system, master task architecture, new API endpoints, and revised configuration options.
- **Test Count** - Increased from 244 to **315 tests** covering STRM repair, TaskMode, HelperCleanupTask orchestration, and config migration.

---

## [1.0.3.0] - 2026-04-09

### Fixed
- **Plugin Logo 404** - `logo.png` now included as physical file in release ZIP alongside `meta.json` with `"imagePath": "logo.png"`. Jellyfin 10.11 serves plugin images from disk, not from embedded resources.
- **SanitizeFileName Null-Char** - `PathValidator.SanitizeFileName` now correctly replaces `\0` (null byte) and all invalid filename characters.
- **Duplicate Config UI** - Removed duplicated "Cleanup Statistics" section in `configPage.html`.

### Changed
- **Plugin.cs** - Removed unused `GetThumbImage()` method and `System.IO`/`System.Reflection` imports.
- **Release ZIP** - Now contains `logo.png` + auto-generated `meta.json` (with guid, version, imagePath, assembly).

---

## [1.0.2.0] - 2026-04-09

### Fixed
- **Subtitle False Positives** - `IsSubtitleSuffix` used a naive "2-3 letter" heuristic that incorrectly matched non-language tokens like "DTS", "HDR", "S01", "720p". Replaced with explicit ISO 639-1/639-2 allowlists (`MediaExtensions.KnownLanguageCodes`, `MediaExtensions.SubtitleFlags`).
- **Exception Handling** - Broadened `catch (Exception)` blocks in `ArrIntegrationService` narrowed to specific types (`HttpRequestException`, `JsonException`, `TaskCanceledException`).
- **`_ = ex;` Anti-Pattern** - Removed meaningless `_ = ex;` assignments in `TrashService`, replaced with descriptive comments.
- **Inconsistent StringComparison** - `CompareRadarrWithJellyfin` / `CompareSonarrWithJellyfin` now enforce `OrdinalIgnoreCase` regardless of caller-supplied `HashSet` comparer.

### Changed
- **Subtitle Allowlists → MediaExtensions** - `SubtitleFlags` and `KnownLanguageCodes` moved from `CleanOrphanedSubtitlesTask` to `MediaExtensions` for central, reusable access.
- **ArrIntegrationService DI** - Now receives `HttpClient` via constructor (from `IHttpClientFactory`) instead of a static instance.
- **CleanupTrackingService Thread-Safety** - `RecordCleanup` and `ResetStatistics` now use `lock` around config read/write/save to prevent race conditions.

### Added
- **New Tests** - `CleanOrphanedSubtitlesTaskTests` (subtitle base name parsing, false-positive regression), `PathValidatorTests` (IsSafePath, SanitizeFileName). Test count increased from 212 to **244**.

---

## [1.0.1.0] - 2026-04-09

### Fixed
- **Config Page** - `<style>` and `<script>` tags moved inside `<div data-role="page">` wrapper; Jellyfin's web client now properly loads the settings page JavaScript and styles.
- **Sidebar Visibility** - Plugin now appears in the Jellyfin dashboard sidebar menu (`EnableInMainMenu = true`, `DisplayName = "Jellyfin Helper"`).

### Changed
- **Test Count** - Increased from 196 to **212 tests** covering additional edge cases for empty media folder cleanup (metadata-only folders, boxset/collection skip, nested audio detection, subtitle-only orphans, various audio/subtitle extensions).

---

## [1.0.0.0] - 2026-04-09

### Added

#### Dashboard & Statistics
- **Media Library Statistics** - Per-library breakdown with video codec, resolution, container format detection.
- **Audio Codec Analysis** - Audio codecs (AAC, FLAC, MP3, Opus, DTS, AC3, TrueHD, Vorbis, ALAC, PCM, WMA, APE, WavPack, DSD) parsed from filenames and extensions, displayed as donut chart.
- **Export as JSON/CSV** - Download complete statistics as file.
- **Historical Trend** - Statistics snapshots saved on every scan (max 365 entries), trend graph shows library growth over time.
- **Cleanup Statistics** - Dashboard shows lifetime bytes freed, total items deleted, last cleanup timestamp.

#### Cleanup Tasks
- **Trickplay Folder Cleanup** - Detects and removes orphaned `.trickplay` folders.
- **Empty Media Folder Cleanup** - Removes media folders that no longer contain video or audio files.
- **Orphaned Subtitle Cleaner** - Detects and removes orphaned subtitle files (`.srt`, `.sub`, `.ssa`, `.ass`, `.vtt`, etc.).
- **Dry-run modes** for all cleanup tasks.

#### Trash / Recycle Bin
- **Trash Service** - Files and folders moved to timestamped trash folder instead of permanent deletion. Expired items auto-purged after configurable retention period.

#### Arr Stack Integration
- **Radarr/Sonarr Comparison** - Compare Jellyfin library with Radarr/Sonarr to find items in both, only in Arr, or only in Jellyfin.

#### Internationalization
- **Multi-language Dashboard** - UI translations for 7 languages: English, German, French, Spanish, Portuguese, Chinese, Turkish.

#### Configuration
- **Library Include / Exclude Lists** - Include or exclude specific libraries from cleanup tasks.
- **Orphan Minimum Age** - Configurable minimum age (days) before orphaned items are eligible for deletion.
- **Music & Boxset Protection** - Music libraries and Boxset/Collection folders are automatically excluded from cleanup.

#### Security / Robustness
- **Rate Limiting** - Statistics endpoint protected (min 30s between scans, HTTP 429).
- **Input Validation** - Path traversal protection, null-byte check, filename sanitization.
- **Caching** - Statistics cached for 5 minutes with `IMemoryCache`.

#### Code Quality
- **196 tests** covering all services, tasks, and edge cases.
- **Automated GitHub Releases** - Pipeline creates ZIP, checksums, and metadata PR.

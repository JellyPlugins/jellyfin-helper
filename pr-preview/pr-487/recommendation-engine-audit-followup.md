# Recommendation Engine audit and follow-up plan

## Checkpoint status

This is a verified **audit checkpoint, not a release or merge approval**.

The current fixes passed 11,518 backend tests, 1,923 UI tests (including the
missing-Windows-environment case), a Release build with zero warnings/errors,
and an expanded Sonar/Roslyn comparison with zero introduced findings.
UI coverage was 97.7% lines and 88.7% branches. Live Docker E2E remains unverified.
These results do not establish absence of design defects or improved real-world
recommendation quality.

Five independent source audits covered training, all scoring partials,
persistence/native lifecycles, the complete primary Discovery/API/UI owners,
and all top-level Engine owners. Primary-file read coverage was explicitly
closed rather than stopping after early findings. A separate cross-layer
validation adjudicated every collected finding.

**32 findings: 30 confirmed, two provisional.** Confirmed findings comprise four
P1, 22 P2 and four P3; 26 existed in the baseline and four were introduced by this
branch. Most confirmations are source-causal traces, not executed integration
regressions. Four training defects also have independently rerun managed probes.

## Branch and review budget

- Preserve and push the current tested checkpoint on `fix/legacy-model-schema-log`.
- Keep its existing review delta at the hard **100 reviewable paths**.
- Implement the complete new audit package on a derived branch,
  `fix/recommendation-engine-audit-followup`, in the same checkout, without a worktree.
- Remove **all temporary CodeRabbit exclusions** on the follow-up branch. Retain
  only the original generated/artifact/documentation filters.
- While the checkpoint is unmerged, review the follow-up against the checkpoint
  branch. A follow-up targeting `main` would inherit the earlier changes and would
  not reset the 100-path limit. Recalculate against the actual intended PR base.
- Do not silently add exclusions, waive the limit, discard tests or move fixes
  into unrelated files. Split coherent review steps if their union exceeds 100.

The straightforward complete correction of L3 requires the ownership manifest
and its two regression classes; F1 requires the controller and submission
regression class. These five additional paths cannot fit the checkpoint's
already-full review budget. Therefore the whole new audit package belongs in
the follow-up, not an expanding repair loop on this checkpoint.

## Release blockers — fix first

| ID | Origin | Defect | Required regression and correction |
| --- | --- | --- | --- |
| L1 — P1 | Baseline | Malformed cold feedback can be deleted or become writable empty state, losing unmigrated dismissal/outcome history. | Preserve exact damaged bytes; withhold fitting/writes until repaired and reread. Cover malformed legacy data, failed deletion, and a later new-owner write. |
| L2 — P1 | Baseline | A missing/unavailable read after observed existence can publish writable emptiness and overwrite a restored original. | Inject post-existence FileNotFound, DirectoryNotFound and I/O failure; restore the original and require reread before any write. Test genuine initial absence separately. |
| L3 — P1 | Introduced | `confirmed-completions-v2.json` is missing from exact uninstall ownership. | Add exact manifest ownership; test current/fallback roots and supported atomic temporary names while preserving foreign lookalikes and media. |
| F1 — P1 | Baseline | Ordinary-user authorization can become stale during coordination/status awaits before the privileged Seerr POST. | Disable/restrict/revoke during the existing await and require zero POSTs. Revalidate authenticated owner/current policy/access at the existing send boundary without another provider request. |

These blockers must be resolved before any clean-release claim.

## Complete remaining finding ledger

| ID | Verdict / origin | Required bounded work |
| --- | --- | --- |
| S1 | Confirmed P2 / baseline | Make a failed reservation journal terminal for the cycle, or publish per-cycle success only after all prerequisites succeed. Repeated same IDs after failure must not permit incumbent/archive scoring; durable spent IDs remain spent. |
| S2 | Confirmed P2 / baseline | Log immutable validated assessment/support or explicitly calibration-only metrics instead of rescoring the entire original acceptance holdout. Test refused, homogeneous, unknown-age and over-limit rows; preserve legacy non-ensemble metrics. No automatic fitting contamination was demonstrated. |
| L4 | Provisional design limitation / baseline | Specify the supported restore/durability contract first. If required, design a bounded durable pending inventory/acknowledgment protocol that distinguishes acknowledged absence from lost required evidence. A counter alone does not prove pending membership. Do not fabricate lost payloads or claim power-loss durability. |
| L5 | Confirmed P2 / introduced | Put native baseline acquisition/admission inside one bounded managed operation so the async caller deadline includes lock/file I/O. Test a real native I/O latch, cancellation, and completion later with the original baseline/acquisition. |
| L6 | Confirmed P2 / baseline | Reconcile current blend bounds after Lazy materialization or use explicit publication. Test the post-factory/pre-publication gap while bounds change from .75 to 0. |
| L7 | Confirmed P2 / baseline | Close registry admission on disposal and define in-flight factory/eviction handoff. Do not return a disposed trainable owner or construct/write after closure; preserve shared Neural and immutable scoring snapshots. |
| L8 | Confirmed P2 / baseline | Sanitize the listed feedback/model/assessment read-write logging boundaries. Sentinel tests must inspect both strings and structured exception objects; retain fixed operation/category/HResult, not private paths/messages/payloads. |
| L9 | Confirmed P2 / introduced | Reclaim known ended/expired native start leases conservatively at the same capacity. Test abandoned starts followed by another user's valid completion. Never invent starts or renew original times; no exhaustive-capture guarantee is inferred from a healthy baseline. |
| T1 | Provisional contract question / baseline | Decide whether retained physical identity legitimately suffices during transient provider absence. Test actual persisted/reloaded identity-store replay for missing/changed/type/excluded/valid provider and independent physical access before changing fallback policy. Never release used aliases or delete dormant originals. |
| T2 | Confirmed P2 / baseline | Exclude the full typed target title, not only its physical GUID, from every historical personal feature input. Test duplicate movie/parent-Series copies across feature families, preserving independent titles, namespaces and unknown-ID isolation. |
| T3 | Confirmed P2 / baseline | Reconstructed candidate and history content-fit inputs must use original/cutoff-qualified tags, not later unqualified library overlays. Extend vector/audience/genre parity tests beyond credit affinities. |
| T4 | Confirmed P2 / baseline | Preserve an old dated event's label, or give a new undated opinion its own bounded unknown-age/no-borrowed-proof view. Test two generations and save/reload with unchanged prediction inputs and sample budgets. Independent acceptance inflation was not demonstrated. |
| T5 | Confirmed P2 / introduced | Mark genuinely observed local popularity/support availability, including zero, in real inference and numeric training producers. Test producer-to-policy writer, local fitting means, external masking and unchanged legacy policy0. Do not mark missing support known merely to avoid imputation. |
| F2 | Confirmed P2 / baseline | Every provider-derived raw keyword/genre/content input must obey the same initial-plus-original-transport-witnessed field subset. Extend concurrent partial-response regressions beyond companies, including empty, wrong ID/type/scope and cutoff cases. |
| F3 | Confirmed P2 / baseline | Match the entire authorized server/profile/root tuple. Test both allowed roots in both orders and an unlisted denied root; share F1's submission regressions. |
| F4 | Confirmed P2 / baseline | Bind personal Trakt cache/backoff leases to an opaque producing account/source identity. Test warm account A to B relink before lookup and during awaits; distinguish same-account renewal without storing credentials or refreshing tokens. |
| F5 | Confirmed P2 / baseline | Retrieve the selected later user's Discovery pool through bounded local pagination/lookup. Test user101 while preserving API/provider limits and cache/order semantics. |
| F6 | Confirmed P3 / baseline | Both card renderers distinguish finite known zero, known positive, explicit unknown and conservative legacy availability. |
| F7 | Confirmed P2 / baseline | Do not publish an inconclusive full50 roster page or contradictory pagination as a complete population. Test a linked user outside the prefix; retain the existing twenty-page limit without extra requests. |
| F8 | Confirmed P3 / baseline | Use function replacement for literal person/company/genre anchors containing dollar replacement directives; cover template and translated-key branches with exact escaping. This is text corruption, not an XSS finding. |
| F9 | Confirmed P2 / baseline | Pin originating active view/generation/client/user/token through admin services lookup, dialogs and new POST submission. Hidden connected views and changed auth must not submit; valid active defaults remain. |
| F10 | Confirmed P2 / baseline | Preserve explicit local provider deferral and its original retry deadline through status selection into existing backoff. Supplier success followed by a no-send status deferral must not become apparent empty Discovery/refetch. No new retry/status/provider calls. |
| E1 | Confirmed P2 / baseline | Revalidate final captured title/current local policy/access at delivery and private publication after ranking. Test inherited-rating refresh in warm/cold paths. The elevated controller alone does not prove ordinary-user disclosure. |
| E2 | Confirmed P2 / baseline | Pin detached provider lookup configuration/scope for the whole generation and admit its scope/stamp before return/publication. Test cached-only A-to-B mutation mid-pass; copying a shared configuration reference is insufficient. |
| E3 | Confirmed P2 / baseline | Canonical typed TV dedup must choose one permitted playable physical representative before selection/publication. Test two unwatched copies plus an independent title, denied copies and verified aliases. |
| E4 | Confirmed P2 / baseline | Detach or truly immutably expose all public/cold/private DTO collections backed by shared candidate state. Downcast-mutation tests must leave another user's same-snapshot features/cards unchanged. No remote JSON mutation exploit was demonstrated. |
| E5 | Confirmed P3 / baseline | Stable canonical title/physical tie keys across pool truncation, equal MMR utility and backfill, with unchanged seeds. Test permutations/count1/cold/warm; do not alter admission tie proof. |
| E6 | Confirmed P3 / baseline | Writer reason anchors come from the exact qualified matched-credit evidence, not a name map authorized by another writer's aggregate affinity. Test unmatched homonymous Alex plus matched Sam; name Sam or omit the anchor. |

## Implementation order

1. L1/L2, then L3, then F1/F3: data preservation, exact uninstall ownership,
   authenticated send-boundary safety.
2. T5 and S1/S2: introduced availability omission and examination/reservation contracts.
3. L6/L7, L5/L9, L8: cache/disposal, bounded native I/O/leases, privacy logging.
4. Resolve T1's contract; fix T4, then T3/F2/E2 with distinct regressions for
   historical timing, transport fields and generation ownership.
5. T2/E3/E5 and E4/E6: canonical titles, deterministic representatives,
   immutable public collections and qualified explanations.
6. F4/F10/F7, then F5/F6/F8/F9: source-bound caches, truthful deferral/roster,
   local UI retrieval, rating/reason integrity and originating-action lifetime.
7. L4: specification and optional implementation only after the required-loss
   fault model and bounded protocol are explicitly accepted.

## Invariants and verification gates

- Raw41 dimensions, derivation4, model-input policy1; preserve exact legacy policy0.
- Heuristic member genre floor1.0 and one central ensemble penalty.
- No forced publication, inflated scores, relaxed gates, tolerance-based lineage
  comparisons, fabricated timestamps/proof, unspent IDs or lost dormant evidence.
- Unknown-age preferences remain bounded fitting evidence, never fresh proof.
- No increased provider/enrichment/status/retry/roster/byte/ticket budgets,
  plaintext credential persistence or Helper-driven token refresh.
- Native original times/epoch/sequence, immutable prediction inputs and shared
  sample budgets remain intact. Missing/unavailable data is not fresh emptiness.
- Each coherent step: asserted failing regression, minimal fix, adjacent focused
  suites, then complete backend/UI, Release warnings-as-errors, expanded static
  differential and independent re-review. Do not count empty/stale/aborted runs.
- Use bounded managed-DLL verification and process-tree watchdogs. No generated
  test executable or new worktree; preserve unrelated work and private data.
- Every new C# file requires a full unit-test class and CONTRIBUTING entry.
- Update all32 ledger IDs with actual outcomes: fixed, explicitly deferred, or
  rejected by demonstrated contract evidence. Do not silently drop independent flows.
- Run real Docker/native SDK/host fault validation when available. Physical
  power-loss durability, alternate-filesystem integration, exhaustive test-source
  coverage and real recommendation quality remain explicitly unverified here.

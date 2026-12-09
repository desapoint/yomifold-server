# Publication structure implementation progress

## T02A — narrow numeric-subtitle grammar (qualified source; draft PR)

### Hosted qualification

- Exact tested PR #156 head: `6b3aaa2e66149862558656f48b713fa125d0cd5c`; base main `cc185ccfeda4e8b11949217ed5646fe91e100ed5`. All applicable workflows completed successfully: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48212592449), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48212592437), [development release](https://github.com/desapoint/yomifold-server/actions/runs/48212592454). Verified job and step conclusions: 12 successful applicable jobs, no failures. Release publication and structural/T01B-specific workflows skipped as intended.
- Foundation smoke steps passed on [Linux](https://github.com/desapoint/yomifold-server/actions/runs/48212592449/job/147992292000), [Windows](https://github.com/desapoint/yomifold-server/actions/runs/48212592449/job/147992292339), and [non-root Docker](https://github.com/desapoint/yomifold-server/actions/runs/48212592449/job/147992292370). Includes the new E19–E23 synthetic fixture in the existing full smoke sequence: raw paths and numeric labels, range coverage, catalog counts, automatic cover, quick/full rescan identity, invalid claims and intake naming roundtrip. Existing foundation tests retained. No separate real-library or Android-device qualification.
- Migration smoke passed Windows and Linux. Release packaging passed Windows ZIP and installer smoke, Linux x64/arm64 archive smoke, Docker amd64/arm64 packaging and WebUI build/tests.
- This ledger-only follow-up does not modify implementation or tests. Fresh checks on the documentation head must be distinguished from the qualified source revision. PR #156 remains draft and unmerged; await explicit owner authorization. Next after qualified merge: T02 typed publication parser.


- Base: main `cc185ccfeda4e8b11949217ed5646fe91e100ed5`; PR #155 was owner-authorized and merged after exact head `490435d5325531bcc85ae2cec722f4badf5ddaf6` passed [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48208358869), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48208358868), [consumer audit](https://github.com/desapoint/yomifold-server/actions/runs/48208358861), [upgrade/filter qualification](https://github.com/desapoint/yomifold-server/actions/runs/48208358998) and [development release](https://github.com/desapoint/yomifold-server/actions/runs/48208358852). Structural parity intentionally skipped. Merge confirmed on main. Fresh main push workflows not reported by connector at inspection.
- [Draft PR #156](https://github.com/desapoint/yomifold-server/pull/156), branch `fix/t02a-numeric-subtitles`, direct from main. Owner plan §7.0.3 and E19–E23, approved repository instructions and existing scan/cover/intake/persistence consumers reviewed. [Impact and acceptance ledger](docs/T02A-NUMERIC-SUBTITLES.md).
- Scope documentation: `66a09be9df5db0b4f3edbc4bd683a4dfb0e24137`.
- Shared chapter suffix classification: `1450ed748c868a03e80c2f309515e4a362f011f8`; archive filename detection delegates to the same classifier: `1595511be7276b5e4ea87f6ec5ebb5717468ec73`; em-dash grouping consistency: `7d3d4b8fa6e5b84c2f73c76549df227bf3b03708`. No volume grammar rewrite. Strong fully spaced numeric lexical titles resolve to first label; compact ambiguous numeric text, malformed chains and descending ranges remain unresolved. Valid whole ranges retain cover-start and scoped filename coverage. Existing folder evidence behavior unchanged.
- Integrated synthetic fixtures: `f216343b74eafeb32f9b6c836ae950e21a37603e`, malformed raw-path coverage without forcing grouping: `f7c1c87a7e5c817243a8204636255d76d04948f5`, unscoped range cover ordering: `feed38054363ddd43311ffdc7643028ae51fb0fb`, intake-generated decimal naming roundtrip: `7c7e6ae64fd63a201c40823717564ae8de685ec0`. Existing tests retained.
- Validation: repository compare confirms narrow source/test/doc changes and branch based on main. Local GitHub DNS/clone, .NET and Docker unavailable; runtime compilation/smoke not executed locally. Latest observed source/test head `7c7e6ae64fd63a201c40823717564ae8de685ec0`: [Primary server foundation](https://github.com/desapoint/yomifold-server/actions/runs/48212541648) in_progress; [T01B catalog consumer audit](https://github.com/desapoint/yomifold-server/actions/runs/48212541696) completed / skipped; [Development release](https://github.com/desapoint/yomifold-server/actions/runs/48212541694) queued; [SQLite migrations](https://github.com/desapoint/yomifold-server/actions/runs/48212541805) queued; [Publication structure parity](https://github.com/desapoint/yomifold-server/actions/runs/48212541776) completed / skipped; [T01B upgrade and filter qualification](https://github.com/desapoint/yomifold-server/actions/runs/48212541656) completed / skipped. **E19–E23 not qualified.**
- Preservation: no schema, API, Android, media mutation or historical inferred-coverage backfill. Prior persisted inferred claims are retained; a normal full verification is not a versioned reviewed correction. Existing unscoped range coverage remains deferred; original paths retain subtitles, without persisted structured title. Ambiguities remain reviewable at their raw paths; typed diagnostics later.
- Remaining: inspect exact candidate CI and correct any compile/smoke failures; qualify E19–E23 on native and non-root Docker and release packages, review compatibility of prior range and grouping fixtures, record actual test output and remaining risks. Keep #156 draft and unmerged until qualification and owner authorization. Next separate task after merge: T02 shared typed parser, then T03 additive schema.
 
## T01B — early catalog/count correction (qualified source)

- Date: 2026-12-08. Status: **Source and tests qualified at 0332929; all five applicable workflows passed; awaiting merge authorization.**
- Baseline `6ad5f7d36fa8f0f83a36244d9f3c0c65efa9f4e2` matches the exact qualified Phase 0.5 head. PR #154 documentation handoff was owner-authorized and merged at `35f25ee0df305a526ba44cca94b3b24c013b26dd`; branch updated with a two-parent merge, retaining both progress histories. No authorization to merge #155.
- Branch: `fix/t01b-catalog-count-correctness`, direct from merged main; independent draft. See [T01B impact and acceptance ledger](docs/T01B-CATALOG-IMPACT.md).
- Baseline migration 0081; candidate additive migration 0082 for explicit chapter declarations and invalidation of derived cover caches. No media, parser, title extraction or reader-boundary changes. T02A not started.
- Local GitHub clone/DNS, .NET and Docker unavailable. Connector code search returned empty for known symbols. Added hosted read-only exact-base consumer audit; inspect its results and baseline CI before any functional changes.
- Remaining: finish integrated runtime validation and fix regressions; qualify all E01–E18 individually, including scoped conflicts, same-database upgrades with historical state/preferences, unavailable media, multiple language/release deduplication, and cache/filter correctness and performance. All required workflows must pass on the final candidate before review.

- Preflight commit: `fed425408fc0637249c370335bd7d309ab450aa5`, [draft PR #155](https://github.com/desapoint/yomifold-server/pull/155). [Initial audit](https://github.com/desapoint/yomifold-server/actions/runs/48179145232) failed at `rg --version` (exit 127; ripgrep absent); install ripgrep in the validation-only job and rerun on the updated base. No consumer or runtime result claimed from the failed run.
- Fresh pre-docs main CI observed: Primary server foundation: success (run 48177471298); Development release: success (run 48177471283); SQLite migrations: success (run 48177471308).

### Consumer audit and reader gap slice

- [Corrected hosted audit](https://github.com/desapoint/yomifold-server/actions/runs/48179828863) passed on merge commit `6098a2fdf8b3e5a7ee0cc1f08f038ef95f05de95`, pinned to main after #154. 325 matches in 45 files. Checked-in impact matrix records line inventory and consumers. No local .NET/Docker tests executed.
- Implemented first reader correction: exact identified missing numeric labels via existing scoped catalog and canonical identity, separate possible numeric gaps, no count-derived terminal chapter, additive API and WebUI, preserve volume continuation/selection and physical data. Added regression assertions in existing synthetic continuation smoke (count-only vs reviewed, decimal and terminal cases); CI pending, E01–E18 not marked passed. Named label ordinal placement and ambiguous scopes need more work.
- Reader slice introduced no schema, parser, scan, release ID or mobile changes.
- Next staged slice adds migration 0082 (explicit declaration attached to existing reference), preview/confirm/withdraw API and WebUI, removes count-generated rows, accepts existing owner history without promoting it and collapses canonical aliases in chapter listing. Existing smoke fixtures requiring remote-only labels now explicitly declare them. Cover/advanced filters, full summary/history and complete regressions still pending; no tests claimed passed for the candidate.
- Reader commit `62fc179c4ce104feaa262d6163bba3f19abd45a9`: audit and migration workflow passed; non-root Docker smoke passed. Native and release jobs not yet fully reported at inspection.
- Declaration commit `2a291bf0dd40301ae8881ca222f716658b46876d`: Linux migration passed; native Linux and Docker foundation smoke failed ([run 48181015386](https://github.com/desapoint/yomifold-server/actions/runs/48181015386)). Linux legacy test fixture did not remove the new table; Docker fixture declared an unscoped label after creating temporary volume-scoped identities. Fixed the fixture teardown and registration ordering; no weakening of conflict validation.
- Staged shared count summary, cover progress and advanced filters use the same canonical catalog projection; separate reported totals from identified counts, historical reads, known missing/unavailable/unresolved counts and scope. Availability filter computes per-group projection in the listing snapshot; performance and complete coverage semantics still need qualification. Updated old Cedar/Oak/Maple and filter tests; candidate runtime evidence pending.
- Summary/filter commit `abb3306d9ca22bf8165415e4bae02083e41667aa` now has successful consumer audit; native Linux frontend/server build reached smoke execution, all required runtime checks are not yet complete.
- Added explicit scope/history provenance in existing identity review, shared logical read state on paged catalog, named missing label ordering only through common reviewed manifest positions, and regression fixtures for actual count/decimal/zero/alias, remote declaration, stale confirmation, withdrawal and reactivation. No new parsing or alternate identity store. These tests are unqualified until hosted results are observed.
- Reader-only revision `62fc179c4ce104feaa262d6163bba3f19abd45a9`: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48180367561), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48180367570), [release](https://github.com/desapoint/yomifold-server/actions/runs/48180367742), and [consumer audit](https://github.com/desapoint/yomifold-server/actions/runs/48180367591) completed successfully. Structural-only parity intentionally skipped. These results do not qualify subsequent commits.
- Integrated summary/filter revision `abb3306d9ca22bf8165415e4bae02083e41667aa`: [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48181685333) and [audit](https://github.com/desapoint/yomifold-server/actions/runs/48181685552) passed. [Foundation](https://github.com/desapoint/yomifold-server/actions/runs/48181685622) failed: native metadata-only fixture attempted an unregistered chapter mark (now 404); Docker mapping fixture expected an old alias as a separate list representative. [Release](https://github.com/desapoint/yomifold-server/actions/runs/48181685369) reported failures. Updated smoke to require explicit declaration before marking and verify one canonical row, stable ID, both releases, alias-filtered access and retained completion. No test result claimed for these fixes yet.
- Retained-history/ordinal/fixture revision `92d20213ede459f6f421153478b10dc6dca583e7`: [audit](https://github.com/desapoint/yomifold-server/actions/runs/48182142203) passed; [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48182142373), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48182142317), and [release](https://github.com/desapoint/yomifold-server/actions/runs/48182142192) were running at inspection. Qualification of the subsequent smoke adjustments is pending.
- This is a staged incomplete draft, not a qualified release. Next: inspect fresh candidate CI failures, validate all outstanding acceptance cases and same-database identity/history preservation, record results, and keep PR #155 unmerged. T02A remains out of scope.

### Same-database qualification and scoped completion follow-up

- Revalidated exact branch head `55240b5586a7b521bbc5a544869a461b296c1a95`, main `35f25ee0df305a526ba44cca94b3b24c013b26dd` (0 behind), owner plan §7.0 and E01–E18, repository instructions and architecture. [Audit](https://github.com/desapoint/yomifold-server/actions/runs/48182537252) and [migration](https://github.com/desapoint/yomifold-server/actions/runs/48182537138) passed on this revision. [Foundation](https://github.com/desapoint/yomifold-server/actions/runs/48182537236) Docker smoke and [release](https://github.com/desapoint/yomifold-server/actions/runs/48182537176) Docker jobs failed in verify_library_releases: old cover expectation treated reported volume total as complete despite an explicitly unread chapter outside volume 1. Corrected fixture to assert retained volume-1 completion, unread chapter 3, scoped reading card and diagnostic payload.
- Added separate T01B qualification workflow pinned to exact PR base/candidate binaries; does not replace structural RF parity or foundation checks. Same database: baseline count-generated marks, conflicting reviewed mapping, physical positions, preferred releases, byte-identical alternate locations, synthetic second owner row, cached summary; assert migration 81→82, unchanged authoritative DB rows, no promotion of historical labels, activation/withdrawal, rescan, metadata shrink, unavailable versus missing and offline recovery. Record before/after JSON and 60-work broad/selective filter timings. No test pass claimed until hosted execution.
- Qualification/benchmark commit: `8a38444ce2007fc825ec4f70ac07a49348b73549`. Separate filter-performance slice: reuse published cohort member keys already returned by the series query, apply identical cheap metadata/search/tag/collection predicates before calculating canonical metrics, materialize only selected metrics and scope the downstream file/volume/page work to those groups. Both passes remain in one read transaction; no new persistent cache or change to owner state. Hosted correctness and benchmark results are pending, and broad coverage still needs one canonical projection per selected work.
- Next: qualify the exact-base gate, inspect fresh smoke and benchmark results, finish case-by-case E01–E18 coverage and frontend evidence.

### Further acceptance coverage

- Performance candidate `2fd185f2f449a89d2aff4367c9bcb021dbd206e4` incorporates preselection/cohort reuse. Its [audit](https://github.com/desapoint/yomifold-server/actions/runs/48183909864) passed; foundation, migrations and packaging were still running. Initial [qualification run](https://github.com/desapoint/yomifold-server/actions/runs/48183740372) failed before runtime at git diff --check: trailing whitespace in impact ledger line 93; removed it. The gate now executes upgrade, exact catalog fixtures and benchmark independently after successful builds/diff, so a runtime regression does not suppress performance evidence.
- Added focused E03/E06/E07/E09/E11 fixtures: seven owned plus fractional missing, named manifest position, twenty contents/forty locations/ten logical chapters, independently scoped reset identities and unresolved alternate edition, explicit review, possible-to-confirmed gap. Corrected unresolved summary to include active manifest claims not represented by a resolved canonical identity, without counting them as additional known publications. New assertions and runtime behavior unverified.
- Next: inspect all three dedicated steps and regular smoke/package results, resolve failures, produce UI evidence and final E01–E18 ledger. Keep PR draft.

### Presentation evidence

- Latest focused-catalog commit `7ff82f90f97b16f0ba49d01517408aa95b542812`. Prior corrective revision `8a38444` passed its non-root Docker foundation job; preselection revision `2fd185f` also passed Docker smoke. Native/release checks remain independently tracked, no later revision inferred green. Added validation-only actual TSX rendering and HTML/screenshot fixture output using existing locked React/Vite dependencies; tests not yet run. No new app dependency or client API change.
- The focused catalog/upgrade/benchmark gate must now execute past the repaired diff check; finish E01–E18 ledger with exact results after the hosted jobs complete.

### First exact-base runtime results and follow-up

- [Qualification run 48184341744](https://github.com/desapoint/yomifold-server/actions/runs/48184341744), head `7ff82f9`: focused catalog step passed (E03/E06/E07/E09/E11 fixtures); upgrade step verified unchanged authoritative state, physical reader bytes, mobile IDs and owner isolation, then failed because declaration preview selected an alias reference instead of its canonical anchor. Prefer the canonical anchor for new declarations after existing active declarations, without changing reviewed mappings or scope-conflict checks. Full upgrade gate remains open.
- Same run, 60 synthetic works: baseline broad/selective median 0.0333/0.0342 s; candidate 5.6777/0.1284 s. Result-count assertions passed but broad latency is unacceptable. Reuse a single prepared canonical summary statement across candidate groups in the same read snapshot, preserving identical detail/filter semantics. This optimization is unmeasured until CI completes; if insufficient, reduce the projection cost without changing identity semantics.
- Latest presentation fixture commit `6a7ab24`: actual TSX SSR evidence workflow pending. All final-head checks, case ledger and benchmark remeasurement remain required. No merge or T02A.

### Qualification checkpoint (not a release gate)

- [Presentation/upgrade/benchmark run 48184605973](https://github.com/desapoint/yomifold-server/actions/runs/48184605973) on `6a7ab248cabfdca757a8f27b9347a98a7626c464`: exact catalog cases passed again; rendered actual TSX fixture assertions passed and five evidence files uploaded ([artifact](https://github.com/desapoint/yomifold-server/actions/runs/48184605973/artifacts/16227023976)). Migration and audit workflows passed. Upgrade failed after the exact-state comparison because the declaration chose a historical alias reference. Repeat benchmark median broad/selective baseline 0.0330/0.0361 s versus candidate 6.4739/0.1288 s; timing step success is not latency qualification.
- Corrective source head `52e6fa902acf536ff14b42840871c5bef64bec0c`: prefer canonical anchor and reuse prepared SQL. [Upgrade/catalog/UI/benchmark](https://github.com/desapoint/yomifold-server/actions/runs/48185130516), [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48185130129), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48185130130), [release](https://github.com/desapoint/yomifold-server/actions/runs/48185130099), [audit](https://github.com/desapoint/yomifold-server/actions/runs/48185130213) pending at inspection. Do not transfer prior passes to this source revision. No local .NET/Docker, real-library or device qualification.
- Next: inspect corrected upgrade and performance results. If broad filter remains slow, implement a cheaper shared owner-independent availability projection rather than weaken count or scope semantics. Close E08 exact named bonus count-refresh, E10 decimal read prerequisite, E15 unreadable-media distinction, E17 full pagination/import isolation and E18 rename/cache-invalidation evidence where the current fixtures do not fully establish the plan requirements. Keep the PR draft until all E01–E18 and required CI are verified; no merge authorization.

### Green CI checkpoint and remaining maintained-summary work

- Tested head `23e6d92e0e8009754ee45c51932430d093dbf665` on base `35f25ee0df305a526ba44cca94b3b24c013b26dd` (zero behind). All five applicable workflows passed, 14 jobs successful: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48185368851) (Windows, Linux, non-root Docker), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48185368795) (Windows/Linux), [development release](https://github.com/desapoint/yomifold-server/actions/runs/48185368816) (WebUI and all five packaging targets; publication skipped for PR), [consumer audit](https://github.com/desapoint/yomifold-server/actions/runs/48185368801), [T01B qualification](https://github.com/desapoint/yomifold-server/actions/runs/48185368819). Structural-only parity skipped as intended. The corrective source commit `52e6fa9` independently passed the same five workflows.
- Same-database upgrade now passed end-to-end: 0081→0082 preserves exact authoritative rows, historical completion/conflicts/preferences, physical reading checkpoints/page bytes, mobile IDs, synthetic other-owner isolation, canonical declaration/withdrawal, count refresh/rescan, and offline/re-add. Focused E03/E06/E07/E09/E11 fixtures and actual React rendering passed. [Evidence artifact](https://github.com/desapoint/yomifold-server/actions/runs/48185368819/artifacts/16228493112).
- Performance (60 synthetic works, median warm HTTP request, run 48185368819): baseline broad 34.37 ms/selective 35.43 ms; optimized candidate broad 170.63 ms/selective 128.81 ms. Prior candidate broad 6473.93 ms. Prepared-query reuse reduced broad latency by 97.36%, but current broad and selective are still 4.96× and 3.64× slower than their baseline in this run. Run 48185130516 independently measured baseline 32.28/32.87 ms vs candidate 144.75/89.63 ms. Correct counts and test completion are verified; performance is not production-qualified.
- Architectural finding: chapter identities, mappings, assets and owner state already persist in SQLite. The advanced filter currently reconstructs the canonical summary for every selected work on each request. Existing `cover_reading_summary` and `cover_reading_dependency` demonstrate maintained derived summaries and dependency invalidation; do not introduce a parallel authoritative chapter model. Recommended next slice: reuse the shared evidence projection to maintain owner-independent availability metrics keyed by the published root/group scope, with indexed filtering, targeted invalidation for evidence/coverage/root/cohort changes, and snapshot-safe refresh. Keep owner-specific progress in the existing owner-scoped path. Compare cold/warm queries and mutation/refresh costs against baseline; verify freshness, no draft leakage, rename/offline recovery, and identity preservation. This is a design recommendation, not yet implemented.
- Existing full suite and focused qualification are green, but the previous ledger's remaining exact fixture gaps (E08 named bonus plus ten chapters across 10→9→null with stable IDs/state; E10 previously read 6.5; E15 unreadable as well as offline; E17 explicit draft/catalog/filter isolation; E18 scoped invalidation and idempotent rename/refresh) have not been independently closed. Keep #155 draft, do not claim final E01–E18 certification or merge, and do not begin T02A. No real-library/device benchmark performed. Local .NET/Docker unavailable; these are hosted results.

### Maintained availability read model — implementation

- Start from `9f41edad5546369a570b3f86c557bf91fac2175c` (draft #155, main unchanged); previous tested revision `23e6d92` had all applicable workflows green but residual filter latency. New additive 0083 creates indexed published root/group availability summaries with exact cohort fingerprint and work dependencies. No canonical identity, owner reading state, provider total or physical media migration.
- Both series and file filters read maintained summary rows. On a miss, compute only that group's six shared canonical aggregates plus existing volume/page fallback facts using the same evidence queries. The response uses the consistent read snapshot, and the derived row is installed only if the snapshot is still current; busy/concurrent writers leave a miss for the next access. This is lazy targeted refresh, not eager full-library backfill. Metadata, coverage, mapping, declaration, association and role changes reuse the existing invalidation event; page-count and alignment changes add explicit invalidation. Owner-only progress/marks do not evict the availability summary. The existing reading cache remains separate; commit the listing snapshot once before persisting either cache. Full reset and synthetic migration downgrades remove the new cache.
- Qualification pending: update benchmark to measure cold, warm and changed-work requests and assert exact cache invalidation, freshness, unchanged rows/owner isolation, restart persistence and result equivalence. Rerun all required workflows before claiming speed gains or acceptance. No T02A; do not merge.

### Maintained-summary qualification fixtures

- Architecture commit `3e56ab6e9858ca9ae21e52b39f907407584639dc`: additive 0083, persisted owner-independent metrics and targeted refresh. Follow-up qualification slice uses exact SQLite root key for joins, explicit dependency cleanup independent of FK settings (0083 is still unshipped), and extended same-database/catalog assertions that compare live details and persisted availability after declarations, mapping, metadata and root availability changes.
- Benchmark now compares the exact base, previous qualified T01B binary (`23e6d92`, 60 works) and maintained-summary candidate on the same hosted runner; baseline and candidate also run on 240 works. Measure first/cold, five warm requests, selective and availability and file queries, one dirty work, mutation and restart. Assert unchanged rows not rewritten, no owner fields, owner-only mark isolation, one-work invalidation and declaration idempotence, page-count dependency, pagination and restart persistence. Broad warm regression ceiling chosen for this synthetic gate: <= max(2x same-run baseline, baseline + 40 ms), and faster than previous T01B on 60 works. Not a real-library SLA.
- Tests and migration downgrade fixtures are committed; results still pending. Keep #155 draft, no merge/T02A.

### Maintained availability performance — verified checkpoint

- Implementation `3e56ab6e9858ca9ae21e52b39f907407584639dc`; validated source and expanded qualification `bdb6c37f50bdd29b0116116313e488d09d6b706a`. Additive migration 0083 stores only rebuildable owner-independent summary/fallback data. Initial [60-work qualification](https://github.com/desapoint/yomifold-server/actions/runs/48191124012) passed: main/candidate warm broad 27.003/11.761 ms, selective 26.737/13.123 ms. Both migration jobs passed, non-root Docker smoke passed on that intermediate revision.
- [Expanded same-run qualification 48191440422](https://github.com/desapoint/yomifold-server/actions/runs/48191440422) passed on `bdb6c37f50bdd29b0116116313e488d09d6b706a`. Exact baseline/previous T01B/candidate binaries. 0081→0083 authoritative state, reader bytes, mobile IDs, owner isolation, declaration withdrawal, offline/re-add, focused catalog and actual React UI assertions passed. Benchmark verified live-detail/summary equality, exact one-work metadata/declaration/page invalidation (59/239 unrelated rows unchanged), no owner-only mark invalidation, no orphan dependencies, declaration idempotence, pagination and reuse after restart at both sizes. [JSON and UI artifact](https://github.com/desapoint/yomifold-server/actions/runs/48191440422/artifacts/16230468859).
- Warm median HTTP request timings, ms (baseline / previous T01B / maintained candidate): 60 broad 33.576 / 152.853 / 14.293; selective 32.751 / 108.516 / 15.916; complete 32.263 / 142.445 / 14.137; files 36.020 / 142.308 / 14.548. At 240 works baseline/candidate: broad 43.639 / 24.647; selective 52.441 / 42.308; complete 44.385 / 24.435; files 46.873 / 26.255. Broad warm latency improved 57.4% and 43.5% vs same-run main, and 90.6% vs prior T01B at 60 works. All synthetic performance assertions passed.
- Tradeoff: candidate cold broad population 117.437/247.036 ms at 60/240; baseline first request 33.979/43.915 ms. Candidate single dirty request 68.518/71.214 ms; first post-restart request 46.182/57.860 ms; subsequent requests do not recompute unchanged groups. Synthetic small-archive fixtures, not a production-library latency certification; one selective sample was 190.1 ms, so median gain is not a worst-case guarantee.
- Exact source-head workflow status at checkpoint: [Publication structure parity](https://github.com/desapoint/yomifold-server/actions/runs/48191440483): skipped; [T01B catalog consumer audit](https://github.com/desapoint/yomifold-server/actions/runs/48191440592): success; [Development release](https://github.com/desapoint/yomifold-server/actions/runs/48191440486): in_progress; [Primary server foundation](https://github.com/desapoint/yomifold-server/actions/runs/48191440476): in_progress; [SQLite migrations](https://github.com/desapoint/yomifold-server/actions/runs/48191440545): success; [T01B upgrade and filter qualification](https://github.com/desapoint/yomifold-server/actions/runs/48191440422): success. Non-root Docker foundation passed on source head. Any remaining native/packaging workflows must complete successfully; do not transfer successes from earlier heads.
- Next: close previously recorded exact E08/E10/E15/E17/E18 fixture gaps not covered by the new tests (notably named bonus count-refresh, previously-read decimal terminal, unreadable media, draft isolation and rename), validate real-library scale if desired, and complete final-head CI. Keep #155 draft and unmerged; T02A not started. Local .NET/Docker execution remains unavailable; observed runtime checks are hosted.

### Final exact acceptance fixture extensions

- Starting head `45fd748d78939f26a0e8e844ec36cff89524ecbc` (zero behind main) passed all five applicable workflows: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48192000172), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48192000074), [release](https://github.com/desapoint/yomifold-server/actions/runs/48192000196), [audit](https://github.com/desapoint/yomifold-server/actions/runs/48192000243), [qualification](https://github.com/desapoint/yomifold-server/actions/runs/48192000207). Structural parity skipped as intended. No transfer of passes to changed tests.
- Extend the existing foundation and qualification fixtures (no new suite): E08 exact 10+named bonus, 10→9→null totals with stable full catalog IDs/marks/preferences; E10 physical decimal read and next/terminal; E15 actual zero-page archive, reader 422, live/persisted owned/unavailable distinction; E17 real intake draft metadata/coverage and published counts/filters isolation; E18 same-bytes rename of sole chapter location with checkpoint, mappings, cache and idempotent scan assertions. All new assertions require hosted execution. Source inspection indicates the existing readable-files predicate does not exclude persisted zero-page evidence; E15 may expose a genuine defect. No runtime production changes in this test-only commit. Do not merge if any assertion or required workflow fails.
- Next: inspect fresh CI, fix actual defects without weakening acceptance assertions, record exact-case results and determine readiness under the owner's conditional merge authorization. No T02A.

### Known unreadable media — narrow evidence correction

- Test-only acceptance commit `89b8fbe92c1153205913e3054e9f3cf4a9390101` triggered full CI; no new assertion result yet. Source review confirmed the existing scan persists `library_content.archive_page_count=0` (0037 allows zero), but the shared readable-file predicate and reader sequence ignored that explicit evidence. Correct those two consumers using one shared predicate. Keep null page counts and all physical coverage/IDs/reading history unchanged; no new probing or parsing. A failed archive open with no stored evidence is still not a verified absence.
- Add 0084 (do not change already-applied 0083): route page-count changes through the existing work invalidation event for both derived caches; clear only derived summary rows on upgrade. Exact base-to-candidate test now requires schema 84. New E15 assertion also checks that the first readable chapter does not advertise a known zero-page next release or falsely mark that label missing.
- All additional tests and runtime correction require hosted CI. No merge or T02A until readiness verified.

### Intake fixture contract clarification

- Candidate `e1691197d1ddb76a235efd4527ee3e803744cae7`: [qualification](https://github.com/desapoint/yomifold-server/actions/runs/48199006141) same-database/rename step passed, focused catalog step pending at inspection. The first test-only head `89b8fbe` also passed the non-root Docker foundation and exact upgrade step; its focused catalog step failed, job log not yet available. Do not infer which assertion failed.
- Source review: `StageImportCoverage` stores pending edits in `import_file_coverage`, and the coverage review API exposes them (existing import-evidence test); `GroupCoverage`/ordinary chapter catalog reads indexed/committed evidence. E17 fixture now explicitly checks staged label 42 via the real intake coverage API, raw indexed label 11 and intake details via the unpublished endpoints, and absence of both labels and staged metadata from the published catalog, summary and indexed filters. This tests the existing approved contract without promoting draft data or adding new import behavior. No production changes in this clarification.
- Fresh hosted results remain required before readiness.

### Exact fixture runtime results and DTO correction

- [Test-only qualification 48198781309](https://github.com/desapoint/yomifold-server/actions/runs/48198781309): E08 full ID/state count-change and E18 rename/checkpoint/cache assertions passed. E15 failed exactly at readability classification (2 readable, 0 unavailable for a real zero-page owned archive). Benchmark and UI steps passed. Production correction `e169119` followed.
- [0084 qualification 48199006141](https://github.com/desapoint/yomifold-server/actions/runs/48199006141): exact upgrade/rename, E08, E15 live and stored counts (2 owned, 1 readable, 1 unavailable, 0 missing) and missing-filter assertions passed. Catalog step stopped at the next assertion with KeyError 'missing'; the existing LibraryChapter DTO intentionally omits false Missing via JsonIgnoreCondition.WhenWritingDefault. Read absent as false, preserving the actual requirement. Remaining E15 reader/filter checks and E17 need fresh execution. Benchmark, UI, migrations and audit passed on that source revision.
- `526b710529d8651781e821ab8a58901942909a66` clarified the intake coverage fixture before this log was available; its new workflow is pending. These are test-contract corrections, not weakened runtime expectations. No merge yet.

### Final-head CI follow-up — acceptance passed, two qualification blockers

- Exact head `40d8f2ac0b93935c6c9777bb668cc09e465b93ab`: [qualification job](https://github.com/desapoint/yomifold-server/actions/runs/48199504643/job/147947884442) passed exact 0081→0084 upgrade, E08/E15/E17/E18 focused assertions (including real unreadable archive, intake isolation and rename), and rendered UI. [Foundation](https://github.com/desapoint/yomifold-server/actions/runs/48199504616), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48199504600) and [audit](https://github.com/desapoint/yomifold-server/actions/runs/48199504575) passed; structural parity intentionally skipped. E10 also explicitly passed in the Linux packaging log before its later unrelated assertion.
- The 60-work benchmark passed all checks: warm broad median main/candidate 34.452/13.974 ms; 59 unrelated rows unchanged. The 240-work benchmark returned the correct broad HTTP result after one metadata mutation, then failed at tests/t01b_qualification.py:668 (full cache row set/unchanged comparison). No diagnostic row diff was recorded. Production ChapterAvailabilityCache.Save intentionally refuses persistence after concurrent data_version changes or SQLITE_BUSY/LOCKED; a safe transient miss is a plausible cause, not established from the log. Retain exact unaffected-row comparisons on every attempt, every HTTP total assertion, first dirty-request timing and exact refreshed metrics; retry only an absent affected row for at most three further requests, record retry count, and fail if the row remains absent. Also require successful repopulation after declaration withdrawal before testing page invalidation, then verify the refreshed page sum. No production cache logic, timeout or performance thresholds changed.
- [Linux x64 packaging job](https://github.com/desapoint/yomifold-server/actions/runs/48199504703/job/147949506158) failed at foundation_smoke.py:4554 (full root DTO equality across restart), the same assertion class previously seen in Phase 0.4 Windows packaging. Other applicable package jobs passed. Root DTO includes live metadata lookup counters calculated from the background job queue; the old assertion did not report the differing fields. Treat progress advancement as a possible cause, not a proven diagnosis. Compare every other root field exactly, including identity/order, scan state, configuration, inventory and revision; require identical metadata cohort total and non-regressing bounded completed/failed counters, log the observed advancement or exact differing fields. Preserve full post-restart file and series equality; existing dedicated metadata-queue tests remain intact. If another field differs, fail with diagnostics.
- This is a test-only qualification correction; no migrations, production source, existing E15/E17 expectations, user data or media changed. Fresh full CI on the correction is required, including both formerly failing gates. No local .NET/Docker run claimed. Keep [PR #155](https://github.com/desapoint/yomifold-server/pull/155) draft/unmerged; T02A remains blocked until all applicable workflows pass and the owner approves merge.


### Final qualification — all applicable workflows green

- Qualified source/test revision: `03329292d99d0222e4aae00e2ddf26d843c65429`; PR [#155](https://github.com/desapoint/yomifold-server/pull/155), base `35f25ee0df305a526ba44cca94b3b24c013b26dd`. Five applicable workflows passed: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48204005972), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48204005987), [release](https://github.com/desapoint/yomifold-server/actions/runs/48204005983), [consumer audit](https://github.com/desapoint/yomifold-server/actions/runs/48204006128), [upgrade/catalog/benchmark/UI qualification](https://github.com/desapoint/yomifold-server/actions/runs/48204006119). 14 successful jobs, zero failed; structural parity and PR release publishing skipped as intended.
- [Qualification log](https://github.com/desapoint/yomifold-server/actions/runs/48204006119/job/147963180787): exact same-database 0081→0084 upgrade, authoritative state, reader bytes, mobile IDs and owner isolation passed. E08 exact ten numbered chapters plus named bonus across 10→9→null; E15 offline/re-add and zero-page owned/unavailable/not missing; E17 staged metadata/coverage isolation; E18 same-bytes rename, checkpoint, reviewed identity and cache preservation; all passed. [Linux x64 packaging log](https://github.com/desapoint/yomifold-server/actions/runs/48204005983/job/147963443879) and [non-root Docker foundation log](https://github.com/desapoint/yomifold-server/actions/runs/48204005972/job/147963181562) explicitly confirm E10 already-read decimal and terminal/next behavior. Full foundation and focused catalog/upgrade/UI suites, including the remaining previously documented E01–E18 fixtures, passed on this revision.
- Both 60- and 240-work benchmark sizes passed targeted metadata/declaration/page invalidation, exact counts, owner mark isolation, unchanged unrelated rows (59/239), idempotent declaration, pagination and restart reuse. First dirty request persisted without retries at both sizes. Same-run warm median main→candidate (ms): 60 broad 34.419→15.155, selective 35.073→16.935, file filter 38.672→15.891; 240 broad 45.884→25.877, selective 55.085→43.193, file filter 48.653→28.731. Broad warm gains 56.0%/43.6%. Cold fill 135.678/268.470 ms, dirty request 84.116/93.039 ms. No real-library or worst-case guarantee.
- Previously failing Linux x64 packaging job passed; exact persisted root configuration and file/series restart assertions retained. Neither this success nor the zero-retry benchmark establishes the causes of the prior intermittent failures; record as unresolved diagnostic risk, not a confirmed production bug. Local .NET/Docker and physical device/real-library testing not performed.
- T01B implementation and hosted qualification complete on the identified source/test revision. This record changes documentation only; no new production/test result is implied for the documentation commit. PR remains draft/unmerged pending owner approval; verify any newly triggered head checks before merge. Next recommended task after authorized merge and green required checks: T02A narrow number/title parsing correction per plan §7.0.3, separate PR. T02A has not started.

## Phase 0.1 — initial parsing and archive discovery relocation

- Date: 2026-12-08.
- Status: Phase 0.1 qualified by hosted CI and merged into main via PR #149 at `0067e52`.
- Plan: owner-provided plan.md; T01/T01A first slice only.
- Main: c39209ce3ef4fe1b0bf77ac4b6f13a82c0e66218.
- Stacked base: PR #148, 87216f86e8d2d3863ce87f3ba8aa59658513b13b; chosen because it is green and touches the same architecture and Docker rules.
- Branch: `refactor/publication-structure-foundation`.
- Baseline CI: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48086568747), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48086568764), [release](https://github.com/desapoint/yomifold-server/actions/runs/48086569304), successful.
- Move manifest and checked consumers: [docs/PUBLICATION-STRUCTURE-IMPACT.md](docs/PUBLICATION-STRUCTURE-IMPACT.md).
- Local limitations: no network access for a Git clone, no .NET SDK or Docker CLI. All reported runtime results are hosted CI results; no local execution or real-library/Unraid platform qualification is claimed.
- Next task after the first slice is qualified: Phase 0.2, relocate scanning/indexing only (`LibraryScanner.cs`, `LibraryScanQueue.cs`, `LibraryFileHasher.cs`, `ScanProgress.cs`, `LibraryStore.Hashes.cs`, `LibraryStore.ScanCheckpoint.cs`). Revalidate actual paths and scope against the plan and repository HEAD. Do not begin it in this PR.

### Implementation evidence

- Documentation and Docker allowlist commit: `9d639aaaba8560f90a388b60c38bae41815782f6`.
- Exact three-file move commit: `4e40b5a0455a6fd86ec29b18c846e5f47dde7468`.
- PR: [#149](https://github.com/desapoint/yomifold-server/pull/149), originally stacked on #148, subsequently retargeted to main and merged.
- RF01: Git tree comparison verified exactly six changed paths in the move commit (three deletions, three additions), original and destination blob IDs identical, old paths absent and each filename present exactly once.
- RF02–RF07: baseline and post-move hosted CI passed on `adab996293b2cba00bc22a552de498affba46b40`; see the verified runs below.
- RF08: SDK compile glob, Docker allowlist, workflow path filters and inspected explicit project links checked; tracked-path search and Git whitespace check passed in the new parity workflow.
- RF09: explicit same-database baseline-to-candidate parity test and cross-revision checkpoint resume passed.
- RF01–RF09 qualified for this structural slice; merge subsequently authorized and completed.

### CI revalidation

Both the move commit `4e40b5a` and progress commit `adab996` completed all three workflows successfully. Verified individual jobs on `adab996`:

- [Foundation](https://github.com/desapoint/yomifold-server/actions/runs/48120044406): Windows 2025, Ubuntu 24.04, non-root Docker AMD64 smoke; frontend build and three JS test files, metadata architecture and provider scheduling all passed.
- [SQLite migrations](https://github.com/desapoint/yomifold-server/actions/runs/48120044381): Windows and Linux passed.
- [Development release](https://github.com/desapoint/yomifold-server/actions/runs/48120044554): planner, WebUI, Windows ZIP/installer, Linux x64/ARM64 and Docker AMD64/ARM64 passed; publishing intentionally skipped for PRs.
- Twelve jobs passed, none failed. PR #149 was open, draft and mergeable. No merges performed.

### Cross-revision qualification

Added `tests/publication_structure_parity.py` and a dedicated PR workflow. The new gate builds the exact PR base and candidate, checks Git rename/blob identity, old-path references and whitespace, starts with an indexed synthetic library on the base binary, compares the same database and media across the candidate restart/rescan/rename, and resumes the existing paused checkpoint fixture with the candidate. The ordinary single-binary smoke path is unchanged. The additional workflow passed, closing the remaining Phase 0.1 gate. Local git clone, .NET and Docker remain unavailable, so no local runtime result is claimed.

### Final Phase 0.1 qualification (2026-12-08)

Validated commit: `77b1cb34257f724a1307e6f0eb0de2fb5be2caf6`; base: `87216f86e8d2d3863ce87f3ba8aa59658513b13b`.

- [Publication structure parity](https://github.com/desapoint/yomifold-server/actions/runs/48123787918) ([job log](https://github.com/desapoint/yomifold-server/actions/runs/48123787918/job/147681193165)): success. Both binaries published; logs explicitly confirm RF01/RF08 Git diff, blob equality, uniqueness and old-path checks; RF09 same-database restart and rescan, coverage, IDs, preferences, progress, page bytes and reuse; rename preservation; and candidate resume of the paused baseline checkpoint with existing queued-review assertions.
- [Foundation](https://github.com/desapoint/yomifold-server/actions/runs/48123787752): native Windows/Linux build, frontend tests, architecture checks, provider scheduling and smoke; non-root Docker smoke all passed.
- [SQLite migrations](https://github.com/desapoint/yomifold-server/actions/runs/48123787920): Windows and Linux passed.
- [Development release](https://github.com/desapoint/yomifold-server/actions/runs/48123787869): all seven applicable jobs passed; publication skipped as expected.

Thirteen jobs succeeded, zero failed; one publication job skipped. RF01–RF09 are satisfied for Phase 0.1 using the baseline/after CI suites and dedicated parity job. The final documentation-only record does not alter the validated code or tests. PR #149 was draft at this qualification checkpoint and subsequently merged; no personal media or live library data was used. Next: independently review and implement Phase 0.2 on the qualified stack after confirming current refs and the plan; do not mix later functional work into it.

## Phase 0.2 — scanning and indexing organization

- Date: 2026-12-08.
- Status: Phase 0.2 qualified by hosted CI and merged into main via PR #150 at `1292c88`.
- Main: `93c1b0319c804c853b7b74efd99f9be4a91ff8d2`; PR #148 merged.
- Base: PR #149, `ca61396cc7f47707dacfe4ceeac6cae3531622b2`, retargeted to main, open/draft and mergeable. All four workflows are green on this head.
- Branch: `refactor/publication-structure-scanning`. Independent stacked PR; no merge authorization.
- Scope: exactly four files into `Scanning/` and two partials into `Storage/Scanning/`, per plan sections 2.3.1–2.3.4. See [impact and exact move manifest](docs/PUBLICATION-STRUCTURE-IMPACT.md).
- Baseline runs: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48126288761), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48126289217), [release](https://github.com/desapoint/yomifold-server/actions/runs/48126288717), [cross-revision parity](https://github.com/desapoint/yomifold-server/actions/runs/48126288850). Thirteen applicable jobs succeeded; release publishing skipped.
- No new schema or behavior, no split of LibraryStore.cs, no API/client changes. Retain the original scan tests and parity workflow.
- Local limitations: no local clone, .NET or Docker; hosted checks supply runtime evidence. No real-library/platform qualification claimed.
- Next recommended task, only after Phase 0.2 RF01–RF09 are green: Phase 0.3 publication persistence. Recheck paths and ownership, particularly release metadata already organized under Library/Metadata/Publication by #148. No subsequent slice included.

### Phase 0.2 implementation evidence

- Documentation and Docker allowlist commit: `82ee70e158abb66a43a6a606a98068afd46247f7`.
- Exact six-file move commit: `6d35f07008fb225284a8d42fccfab614d3232dc6`.
- PR: [#150](https://github.com/desapoint/yomifold-server/pull/150), original base `refactor/publication-structure-foundation` (PR #149), subsequently retargeted to main and merged.
- RF01: inspected original and destination Git trees; exactly twelve changed paths in the move commit (six old removed, six new added). Each original blob ID matches its destination and each filename appears exactly once. GitHub compare against the stacked base reports six renames with zero added/deleted C# lines; remaining five changed paths are docs/progress and the two-line Docker allowlist.
- RF02–RF07: baseline and candidate hosted builds, tests and package checks passed.
- RF08: inspected SDK compile globs, explicit test links, Docker recursive copy and CI path filters. Candidate hosted old-path/whitespace audit passed.
- RF09: unchanged same-database rescan/rename/checkpoint test passed.
- All RF01–RF09 gates qualified. Phase 0.3 followed in a separate PR; merge subsequently authorized.

### Final Phase 0.2 qualification (2026-12-08)

Validated head: `f33dfa521558d8dfa7f00f4fe27f7de0f9509068`; base: `ca61396cc7f47707dacfe4ceeac6cae3531622b2`.

- [Publication structure parity](https://github.com/desapoint/yomifold-server/actions/runs/48130099229) ([job log](https://github.com/desapoint/yomifold-server/actions/runs/48130099229/job/147703646329)): passed. Logs explicitly confirm six byte-identical moves, RF01/RF08 path/whitespace/uniqueness checks, and RF09 preserved same-database identities, reviewed coverage, preferences, progress, page bytes, reuse and rename behavior; a paused baseline checkpoint resumed with the candidate and queued-review assertions passed.
- [Foundation](https://github.com/desapoint/yomifold-server/actions/runs/48130099234): Windows/Linux native publication and smoke, Node frontend tests, metadata architecture, scheduling tests and non-root Docker smoke passed.
- [Migrations](https://github.com/desapoint/yomifold-server/actions/runs/48130099227): both platforms passed.
- [Development release](https://github.com/desapoint/yomifold-server/actions/runs/48130099220): seven applicable jobs passed, publish skipped as expected.

Thirteen jobs passed, zero failed. Final qualification record changes documentation only; production and test blobs remain identical to the validated revision. No local .NET/Docker execution or live-library qualification claimed. Proceed with Phase 0.3 only in its own PR.

## Phase 0.3 — publication persistence organization

- Date: 2026-12-08.
- Status: Phase 0.3 qualified by hosted CI at `28088b706069546aaaece09e554749d04d7acaa2` and merged into main via PR #151 at `3c8e537`.
- Base: PR #150, `ab18e36b4f14a19b8c2c1bc52d9527e374eb9faf` (documentation-only qualification record following green `f33dfa5`).
- Branch: `refactor/publication-structure-persistence`. Separate stacked PR; no merge authorization.
- Scope: relocate eight existing LibraryStore partials into `Storage/PublicationStructure/` per plan section 2.3.2. Preserve the current metadata location of `LibraryStore.ReleaseMetadata.cs` as an explicitly documented current-HEAD exception; do not duplicate or move provider/metadata infrastructure.
- Baseline: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48130099234), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48130099227), [release](https://github.com/desapoint/yomifold-server/actions/runs/48130099220), [parity](https://github.com/desapoint/yomifold-server/actions/runs/48130099229); 13 jobs passed, zero failed.
- Exact manifest and consumer impact: [impact document](docs/PUBLICATION-STRUCTURE-IMPACT.md). Same namespace, SQL, schema, API, state and reading behavior; no new test expectations.
- Local clone/.NET/Docker and real-library qualification unavailable. Reuse hosted RF01–RF09 before declaring completion.
- Next task after qualified Phase 0.3: Phase 0.4 reader and continuity relocation; validate actual paths and retain all reader/mobile API contracts. Do not implement it here.

### Phase 0.3 implementation evidence

- Documentation and Docker allowlist commit: `384076a7a9b9b933fb6e6c4a3f06fb3d0f7defae`.
- Exact eight-file move commit: `2e56fb29591fd82914394178b679ba11ed58e34f`.
- PR: [#151](https://github.com/desapoint/yomifold-server/pull/151), originally stacked on PR #150, subsequently retargeted to main and merged.
- RF01: Git trees show exactly 16 changed paths in the move commit (eight removed and eight added); every destination blob matches its original, with no duplicate filenames. GitHub compare shows eight zero-line renames. The existing release-metadata partial remains byte-identical at its established path.
- RF02–RF07: baseline and candidate CI passed.
- RF08: SDK compile globs, test links, Docker allowlist and workflow guard checked; hosted path/whitespace audit passed.
- RF09: unchanged cross-revision indexed-library and checkpoint fixture passed.
- All RF01–RF09 qualified. Phase 0.4 starts independently from merged main.

### Final Phase 0.3 qualification and sequential merges (2026-12-08)

Validated Phase 0.3 head: `28088b706069546aaaece09e554749d04d7acaa2`.

- [Foundation](https://github.com/desapoint/yomifold-server/actions/runs/48137133074), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48137133032), [release](https://github.com/desapoint/yomifold-server/actions/runs/48137133014) and [cross-revision parity](https://github.com/desapoint/yomifold-server/actions/runs/48137132523): all passed. Thirteen applicable jobs succeeded; publication skipped.
- [Parity job log](https://github.com/desapoint/yomifold-server/actions/runs/48137132523/job/147728538309) confirms eight byte-identical moves, RF01/RF08 path/whitespace/uniqueness and RF09 same-database coverage, IDs, preferences, progress, page bytes, reuse, rename and checkpoint resume.

Owner-authorized sequential merges into main:

| PR | Merge commit | Validated head |
| --- | --- | --- |
| #149 | 0067e52008967bfdf2536020fa3810e61ba315d4 | ca61396cc7f47707dacfe4ceeac6cae3531622b2 |
| #150 | 1292c884c11f8be609fb69ac2c9698f35a195f94 | ab18e36b4f14a19b8c2c1bc52d9527e374eb9faf |
| #151 | 3c8e537e4dd4a27ae703925d3f0df63bea3324d0 | 28088b706069546aaaece09e554749d04d7acaa2 |

Each retargeted diff was checked and the new main base tree matched the previously tested base byte for byte. Existing head checks were all green; no new retargeted workflow execution is claimed. Each merge tree matches the qualified head. Fresh main push CI is separate. From here use one structural PR directly against merged main at a time, qualify it and obtain owner-authorized merge before starting the next slice.

## Phase 0.4 — reader and continuity organization

- Date: 2026-12-08.
- Status: Phase 0.4 qualified by hosted CI at `04229564a0190dc37914edc8cd1a9fed197cb968` after a Windows packaging retry; PR #152 merged into main at `effecfa`.
- Base: main `3c8e537e4dd4a27ae703925d3f0df63bea3324d0`, full Git tree identical to qualified Phase 0.3 head. Fresh main push workflows subsequently all passed.
- Branch: `refactor/publication-structure-reading`. Independent PR against main; owner subsequently authorized and completed merge.
- Scope: two BookReader partials to `Reading/`; four LibraryStore reader partials to `Storage/Reading/` per plan section 2.3.2. Exact blob manifest and consumer impact in [impact document](docs/PUBLICATION-STRUCTURE-IMPACT.md).
- Preserve page revision, ordered manifests, IDs, alignment, progress, cache keys, token behavior, namespaces, schema, API, and tests. Reader preferences/profiles/detection and endpoints remain at their existing paths.
- Reuse existing hosted RF01–RF09, native Windows/Linux, non-root Docker, migrations, frontend and packaging workflows. Local clone/.NET/Docker and real-library qualification unavailable.
- Next task after Phase 0.4 qualification and merge: Phase 0.5 intake persistence and endpoint relocation. Do not implement that slice here.

### Phase 0.4 implementation evidence

- Documentation, prior merge ledger and Docker allowlist commit: `4832723e064c62ce3efc6fa0145aa01d4a8e6854`.
- Exact six-file move commit: `f869ad703bb7d8e2847bb47a472ecc3541ad2908`.
- PR: [#152](https://github.com/desapoint/yomifold-server/pull/152), directly against main, merged.
- RF01: tree comparison verified six deleted old paths and six byte-identical new paths; each moved filename exists exactly once. GitHub compare shows six zero-line renames plus five documentation/Docker paths.
- RF02–RF07: main baseline and candidate hosted CI passed.
- RF08: SDK recursive compilation, explicit test links, Docker allowlist and path filters inspected; full hosted path/whitespace audit passed.
- RF09: existing same-database rescan, rename, page bytes and checkpoint parity fixture passed unchanged.
- All RF01–RF09 qualified; owner-authorized merge completed after the final-head retry passed.

### Final Phase 0.4 qualification (2026-12-08)

Validated candidate: `eaa1c432d993f5200a89ea79dd0cb6095cd17042`; exact tested main base: `3c8e537e4dd4a27ae703925d3f0df63bea3324d0`.

- [Foundation](https://github.com/desapoint/yomifold-server/actions/runs/48146984323): native Windows/Linux build and foundation smoke, frontend tests, metadata architecture, scheduling tests and non-root Docker smoke passed.
- [Migrations](https://github.com/desapoint/yomifold-server/actions/runs/48146986278): Windows and Linux passed.
- [Development release](https://github.com/desapoint/yomifold-server/actions/runs/48146984318): seven applicable jobs passed, publication intentionally skipped on PR.
- [parity](https://github.com/desapoint/yomifold-server/actions/runs/48146984343) ([job log](https://github.com/desapoint/yomifold-server/actions/runs/48146984343/job/147763508154)): both binaries published; logs explicitly confirm six byte-identical moves, RF01/RF08 path/whitespace/uniqueness, RF09 preserved same-database IDs, coverage, preferences, progress, virtual page bytes, reuse and rename behavior, and successful resume of a paused baseline checkpoint on the candidate.

Thirteen applicable jobs succeeded, zero failed. All RF01–RF09 gates are qualified on the tested revision. The final evidence commit is documentation-only, leaving validated code and tests unchanged.

Main post-merge CI for `3c8e537`: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48146434938), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48146434922) and [development release](https://github.com/desapoint/yomifold-server/actions/runs/48146434841) all passed, including the main release publish job. No local runtime or real-library qualification claimed. PR #152 was draft at this qualification checkpoint; its subsequent final-head retry and merge are recorded below.

### Phase 0.4 final-head retry and merge (2026-12-08)

- Final head `04229564a0190dc37914edc8cd1a9fed197cb968`: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48154696625), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48154696645), [parity](https://github.com/desapoint/yomifold-server/actions/runs/48154696628) and [development release](https://github.com/desapoint/yomifold-server/actions/runs/48154696585) all ultimately passed. [Parity log](https://github.com/desapoint/yomifold-server/actions/runs/48154696628/job/147790782184) confirms six exact moves and all RF01/RF08/RF09 assertions.
- Initial Windows ZIP smoke failure: `tests/foundation_smoke.py:4394`, `assert browser.roots() == roots` after restart ([failed job](https://github.com/desapoint/yomifold-server/actions/runs/48154696585/job/147791315632)). The only difference from the prior green head was documentation. Same-revision failed-job retry [147841798993](https://github.com/desapoint/yomifold-server/actions/runs/48154696585/job/147841798993) passed both ZIP and installer smoke tests. No source/test changes or skipped assertions. Root cause unconfirmed; investigate separately if the intermittent failure recurs.
- Owner-authorized merge: [`effecfa`](https://github.com/desapoint/yomifold-server/commit/effecfae132a33b5bf132e0d91b82d9010b4df72); main full tree `7a3985b960f3cfc373b334fbff977abb3efab7ab` equals the qualified PR head exactly. Fresh main CI is separate: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48171169136), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48171168768), [release](https://github.com/desapoint/yomifold-server/actions/runs/48171168806) pending at implementation start.

## Phase 0.5 — intake persistence and endpoints

- Date: 2026-12-08.
- Status: Phase 0.5 qualified on `0201ce1`; PR #153 merged into main at `6ad5f7d`.
- Base: main `effecfae132a33b5bf132e0d91b82d9010b4df72` (exact qualified Phase 0.4 tree).
- Branch: `refactor/publication-structure-intake-endpoints`; separate PR against main.
- Scope: two existing LibraryStore partials to `Storage/Intake/` and three existing chapter/reader/Yomi endpoint files to `Endpoints/` per plan section 2.3.2. See [impact and exact manifest](docs/PUBLICATION-STRUCTURE-IMPACT.md).
- Retain all namespace, partial class, route, DTO, authorization, revision, SQL, schema, API and reading contracts. No extra intake/endpoint relocations or functional changes. Reuse existing hosted RF01–RF09 and ordinary CI.
- Local clone/.NET/Docker and real-library qualification unavailable. Candidate must pass all gates before merge. Next task after the qualified and merged Phase 0.5: T01B catalog/count correction (not Phase 1 parser work).

### Phase 0.5 implementation evidence

- Documentation, prior merge/retry ledger and Docker allowlist commit: `8bd3bb2ee9c361f1594a3999230540f96ab8e76d`.
- Exact five-file move commit: `35705b2c0e2f04ef1d89ec5cc443c8dce7229b4b`.
- PR: [#153](https://github.com/desapoint/yomifold-server/pull/153), directly against main, merged.
- RF01: tree comparison verified five deleted old paths and five byte-identical destinations; each moved filename exists exactly once. GitHub compare shows five zero-line renames and five documentation/Docker paths.
- RF02–RF07: baseline and candidate hosted CI passed.
- RF08: SDK compile globs, test links, Docker allowlist and workflow filters inspected; hosted old-path/whitespace audit passed.
- RF09: unchanged cross-revision indexed-library, rename, progress, page bytes and checkpoint parity test passed.
- All RF01–RF09 gates passed and owner-authorized merge completed. Next functional task T01B, followed by T02A. No later phase implemented.

### Final Phase 0.5 qualification and Phase 0 completion (2026-12-08)

Validated PR #153 head: `0201ce17f10b9e7fc1c6bd5d6c508596e8e61bfc`; exact main base: `effecfae132a33b5bf132e0d91b82d9010b4df72`.

- [Foundation](https://github.com/desapoint/yomifold-server/actions/runs/48171619450), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48171617461), [development release](https://github.com/desapoint/yomifold-server/actions/runs/48171619335), and [cross-revision parity](https://github.com/desapoint/yomifold-server/actions/runs/48171617725) all passed: 13 applicable jobs, zero failed; PR release publication intentionally skipped. Windows ZIP and installer smoke tests passed.
- [Parity log](https://github.com/desapoint/yomifold-server/actions/runs/48171617725/job/147850786650) explicitly verifies the five exact moves, RF01/RF08 source layout checks and RF09 same-database coverage, IDs, preferences, progress, page bytes, reuse, rename and checkpoint resume. All RF01–RF09 qualified.
- Phase 0.4 post-merge main workflows also passed: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48171169136), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48171168768), [release](https://github.com/desapoint/yomifold-server/actions/runs/48171168806).
- Owner-authorized merge of [PR #153](https://github.com/desapoint/yomifold-server/pull/153) into main: [`6ad5f7d`](https://github.com/desapoint/yomifold-server/commit/6ad5f7d36fa8f0f83a36244d9f3c0c65efa9f4e2). Verified main tree `d5f5d3bcd3729ffbb7984da3916476a0da341649` equals tested head exactly. Fresh post-merge main [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48177471298), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48177471308), and [release](https://github.com/desapoint/yomifold-server/actions/runs/48177471283) were pending at handoff.

Cumulative GitHub comparison against post-#148 main `93c1b0319c804c853b7b74efd99f9be4a91ff8d2` confirms exactly 28 zero-line C# renames, no other server source changes. The previously organized `LibraryStore.ReleaseMetadata.cs` remains in its existing metadata location. All five slices were qualified and merged in order. The cumulative non-source changes consist of Docker inclusion, documentation and the cross-revision validation-only test/workflow.

The Windows root-persistence smoke assertion from Phase 0.4 remains a recorded intermittent-risk observation; its same-revision retry and subsequent Phase 0.5 packaging checks passed, but the original root cause was not established. No local .NET/Docker, actual Android device or real-library runtime qualification is claimed.

T01A structural implementation and PR qualification complete. Next: T01B catalog/count correctness in a separate functional PR from main, after checking post-merge CI and the authoritative plan. T02A follows separately. No functional implementation has started.

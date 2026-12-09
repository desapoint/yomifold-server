# T01B — catalog and chapter-count correctness

Status: **Hosted qualification passed at 0332929 — awaiting owner-approved merge**. Owner-provided plan.md sections 7.0, 11.7 (E01–E18), and 12.1 are the acceptance specification. No parser, archive discovery, title extraction, new provider, page-boundary, virtual-ID or Android behavior changes (T02A and later are excluded).

## Verified starting point (2026-12-08)

- Main: `6ad5f7d36fa8f0f83a36244d9f3c0c65efa9f4e2`. PR #153 merged; the recursive Git tree equals its qualified head `0201ce17f10b9e7fc1c6bd5d6c508596e8e61bfc`; compare is empty. Foundation [48171619450](https://github.com/desapoint/yomifold-server/actions/runs/48171619450), migrations [48171617461](https://github.com/desapoint/yomifold-server/actions/runs/48171617461), release [48171619335](https://github.com/desapoint/yomifold-server/actions/runs/48171619335), parity [48171617725](https://github.com/desapoint/yomifold-server/actions/runs/48171617725) successful. Latest migration 0081; no new schema approved by this preflight. Main post-merge [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48177471308) passed; [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48177471298) and [release](https://github.com/desapoint/yomifold-server/actions/runs/48177471283) in progress at inspection.
- PR #154 was owner-authorized and merged into main at `35f25ee0df305a526ba44cca94b3b24c013b26dd`; verified docs-only delta, incorporated into this branch with both progress entries preserved. Production baseline is unchanged. First audit [48179145232](https://github.com/desapoint/yomifold-server/actions/runs/48179145232) failed because ripgrep was absent (exit 127); correct the CI setup, not the source or acceptance criteria. Main post-merge CI observed: Primary server foundation: success (run 48177471298); Development release: in_progress (run 48177471283); SQLite migrations: success (run 48177471308).
- Read AGENTS.md and inspect approved scope, architecture, publication/reader/duplicate/metadata documentation at the pinned ref. F03, F04 and existing reading and reviewed association behavior remain authoritative. No upstream code, dependencies or personal media are introduced.
- Local clone is blocked (GitHub DNS unavailable), .NET SDK and Docker CLI are absent. Connector code search returned zero matches even for known symbols. Do not treat that as an exhaustive inventory. A hosted baseline `rg` audit is required, and its results must be reviewed before any production edit.

## Initial confirmed impact map (not exhaustive)

Paths are relative to repository root. The exact baseline search inventory is recorded below; see the linked job log for matched lines. The staged reader correction uses existing catalog evidence; other consumers remain open.

| Area | Current dependency / intentional correction |
| --- | --- |
| src/MangaOrganizer.Server/Storage/PublicationStructure/LibraryStore.ChapterCatalog.cs | `AllChapterNumbers` recursively generates labels from reported count; `CompletedChapterNumbers` clips history to positive integers; labels union explicit coverage/manifests and numbers. `ListedChapterCatalog` only removes certain same-label aliases. Catalog paging/filters and AssignChapterVolumes share the labels. Replace with explicit evidence and canonical scope, keep historical references separately and reviewed assignments intact. |
| src/MangaOrganizer.Server/LibraryStore.CoverReading.cs | `ReadChapterProgress` integer-casts/clips labels and substitutes provider total for denominator; `ReadCoverProgress` uses equality for caught-up; local file/volume fallbacks and cached work dependencies must be preserved. |
| src/MangaOrganizer.Server/Storage/Reading/LibraryStore.ReaderContinuation.cs | `GapEnd` uses provider total as last numeric label; `MissingRanges` only handles integers. Existing selection/handoff must remain; explicit missing labels and possible numeric gaps need separate contracts. Keep existing volume continuation. |
| src/MangaOrganizer.Server/Storage/PublicationStructure/LibraryStore.ChapterIdentities.cs, LibraryStore.CanonicalChapterState.cs, LibraryStore.WorkIdentity.cs, LibraryStore.SeriesChapterMap.cs | Existing durable reference/mapping/exclusion/state and scoped manual/edition membership; reuse rather than introduce competing identity/state. Verify legacy mark-only rows, owner isolation, preview/revision and undo. |
| src/MangaOrganizer.Server/Endpoints/ChapterEditionEndpoints.cs | Existing tuple/canonical mark and assignment APIs, authorization and antiforgery. Add explicit declaration/review route and UI before rejecting unknown new mark labels; preserve existing historical references. |
| src/MangaOrganizer.Server/LibraryStore.VolumeProgress.cs, LibraryStore.Series.cs, LibraryStore.PublishedSeries.cs, LibraryStore.AdvancedFilters.cs, LibraryStore.Covers.cs | Audit all default inventory, series counts/filter/cache consumers and volume mark overrides. Distinguish reported, identified, owned, readable, missing, unknown/unavailable. |
| client/src/SeriesStructureOverview.tsx, SeriesChapterMapDialog.tsx, seriesStructure.ts, Catalog.tsx, CatalogFilters.tsx, CatalogInventory.tsx, ReaderFinishTile.tsx, library.ts | Existing summary, catalog, manual mapping, filters and gap UI; use shared controls and additive API, no client-side generation. Verify all actual imports/callers via full audit. |
| src/MangaOrganizer.Server/Storage/Reading/LibraryStore.YomiReading.cs, Endpoints/YomiReadingEndpoints.cs; extensions/mihon; Android | Preserve content/slice IDs, page bounds, reader payload compatibility and full-file fallback. Verify shared consumers, no mobile changes planned. |
| tests/foundation_smoke.py, tests/series_chapter_map.test.mjs, tests/file_coverage.test.mjs, tests/migrations_smoke.py | Existing regressions retained except explicit intentional replacements in plan 7.0.2. Add E01–E18, verify all hosted native/Docker/frontend/migration/release gates and same-database preservation; do not weaken tests or call an audit a runtime pass. |

## Mandatory cutover and acceptance

- Explicit identities and reviewed membership determine catalog rows and counts; provider totals are nullable separate metadata and never labels. Legacy inferred coverage remains visible with provenance; no rescan or new archive discovery. Distinct canonical IDs, not matching numeric strings, determine resolved counts; unknown scope and historical owner state remain distinct.
- Declare an exact new label with reviewed scope/conflict preview and explicit confirmation before marking/assignment, including zero, decimal and named extras. Existing tuple/canonical and batch marks, reviewed links, preference/progress/history, CSRF/authorization, idempotency and stale protection must survive.
- A count gap is not a missing label. Exact known missing, unavailable and possible numeric gaps are separate. Reader continuation and cover status use the same scoped catalog; preserve physical positions, release selection, full-file/volume fallback and cached summary invalidation.
- Run every E01–E18 acceptance case, all prior valid behavior tests, deliberate smoke replacements listed in 7.0.2 and report before/after JSON and fixture/UI output. No isolated production SQL edit or shipping mismatched semantics; complete the integrated cutover in this draft before requesting review. No T02A.

## Verified hosted consumer inventory and staged reader cutover (2026-12-08)

[Audit run 48179828863](https://github.com/desapoint/yomifold-server/actions/runs/48179828863) ([job log](https://github.com/desapoint/yomifold-server/actions/runs/48179828863/job/147879486473)) passed at `6098a2fdf8b3e5a7ee0cc1f08f038ef95f05de95`, checking out main `35f25ee0df305a526ba44cca94b3b24c013b26dd`. Ripgrep found 325 matched source lines in 45 files; includes immutable migrations and provider metadata writers that must retain count semantics. Full line inventory below. Additional inspected readers include Yomi and canonical-state/edition consumers; no mobile transport or ID changes. This is static evidence, not runtime qualification.

The advanced availability filter also uses integer chapter slots and reported totals to infer missing/completeness; preserve reported-count filters but correct this projection. Metadata persistence owns details/default inventory selection and currently derives available/read counts from tuple rows. Cover cache invalidation and volume/file fallback must be qualified together. Existing client structure code is an evidence review display, not a replacement authoritative chapter catalog. The `FinishedOneShot` provider-backed inference needs explicit review during the integrated catalog cutover to preserve the existing reviewed one-shot workflow without general count-based invention.

Reader slice: use the existing catalog's explicit `identified` evidence and canonical crosswalk to obtain exact missing labels, never use provider chapter total as a final label, keep possible internal integer gaps distinct, and do not infer positions for unplaced names. Preserve ordinary next selection, volume gap behavior and resume handoff. Use additive JSON fields and existing integer ranges for confirmed integers only; WebUI distinguishes known from possible gaps. Named nonabsolute or ambiguously scoped entries remain unresolved; explicit ordinal placement is not yet complete. Update the exact Reading Gap fixture to check both count-only and reviewed membership; add decimal-gap and terminal count cases. E03/E09–E11 are **not qualified** until native/Docker checks pass and integrated catalog/count semantics are complete. No schema, parser, scan, physical progress or mobile changes in this commit.

| Baseline source | Matching line numbers |
| --- | --- |
| `client/src/CatalogFilters.tsx` | 12, 13, 33 |
| `client/src/CatalogInventory.tsx` | 27, 28, 80, 746, 781, 785, 800, 848, 889, 890, 891, 892, 941 |
| `client/src/EditionCoverage.tsx` | 201, 358, 422 |
| `client/src/IntakeSeriesMatch.tsx` | 64, 103, 134, 187, 214, 215, 221 |
| `client/src/LibraryAssociation.tsx` | 19 |
| `client/src/LibraryCoverSettings.tsx` | 94, 96, 106, 114 |
| `client/src/MetadataComparison.tsx` | 138 |
| `client/src/ReaderFinishTile.tsx` | 9, 37 |
| `client/src/SeriesChapterMapDialog.tsx` | 73, 83, 85, 138, 169 |
| `client/src/SeriesInfo.tsx` | 49, 72, 74, 139, 182, 373, 467, 531, 608, 716, 717, 1024, 1193 |
| `client/src/SeriesStructureOverview.tsx` | 38 |
| `client/src/seriesStructure.ts` | 33, 35, 62, 63 |
| `src/MangaOrganizer.Server/DatabaseMigrations.cs` | 59, 91, 95, 249 |
| `src/MangaOrganizer.Server/Endpoints/ChapterEditionEndpoints.cs` | 83, 87, 99, 157, 179 |
| `src/MangaOrganizer.Server/Library/Metadata/Endpoints/MetadataEndpoints.cs` | 10, 45, 120, 140 |
| `src/MangaOrganizer.Server/Library/Metadata/Persistence/LibraryStore.Metadata.cs` | 9, 82, 162, 163, 239, 258, 276, 286, 289, 305, 316, 320, 353, 555, 556, 568, 573, 628 |
| `src/MangaOrganizer.Server/Library/Metadata/Publication/PublicationSummaryRefresh.cs` | 21, 22, 29, 30 |
| `src/MangaOrganizer.Server/Library/Metadata/Refresh/MetadataRefreshPlan.cs` | 46, 47, 410 |
| `src/MangaOrganizer.Server/LibraryStore.AdvancedFilters.cs` | 7, 10, 11, 13, 42, 43, 47, 77, 78, 80, 86, 87, 91, 173, 186, 187, 192, 201 |
| `src/MangaOrganizer.Server/LibraryStore.CoverReading.cs` | 8, 11, 16, 17, 33, 35, 37, 40, 44, 49, 52, 58, 60, 62, 70, 73, 153, 154, 156, 158, 162, 163, 164, 170, 180, 190, 192, 193, 196, 198, 199, 208, 209, 212, 213, 220, 226, 227, 249, 251, 252, 254, 255, 259 |
| `src/MangaOrganizer.Server/LibraryStore.ReleaseProgress.cs` | 28, 29, 34 |
| `src/MangaOrganizer.Server/LibraryStore.Series.cs` | 8, 19, 140, 163, 181, 193, 253, 267, 285, 286 |
| `src/MangaOrganizer.Server/LibraryStore.VolumeProgress.cs` | 15, 16, 51, 56, 61 |
| `src/MangaOrganizer.Server/LibraryStore.cs` | 132, 168 |
| `src/MangaOrganizer.Server/Migrations/0005-series-metadata.sql` | 12 |
| `src/MangaOrganizer.Server/Migrations/0036-canonical-chapters.sql` | 44 |
| `src/MangaOrganizer.Server/Migrations/0064-metadata-field-origins.sql` | 33, 50, 52 |
| `src/MangaOrganizer.Server/Migrations/0072-provider-neutral-chapter-coverage.sql` | 20, 28 |
| `src/MangaOrganizer.Server/Providers/MangaBaka/MangaBakaClient.cs` | 39 |
| `src/MangaOrganizer.Server/Providers/Metadata/AniList/AniListCatalogProvider.cs` | 40 |
| `src/MangaOrganizer.Server/Providers/Metadata/AniList/AniListMetadataMatch.cs` | 6, 18, 22 |
| `src/MangaOrganizer.Server/Providers/Metadata/AniList/Legacy/LegacyImportProviderDraftMigration.cs` | 163 |
| `src/MangaOrganizer.Server/Providers/Metadata/Common/PublicationSummary.cs` | 6, 11 |
| `src/MangaOrganizer.Server/Providers/Metadata/MangaBaka/MangaBakaMetadataProvider.cs` | 49, 88 |
| `src/MangaOrganizer.Server/Storage/PublicationStructure/LibraryStore.CanonicalChapterState.cs` | 69, 152, 158, 171, 197 |
| `src/MangaOrganizer.Server/Storage/PublicationStructure/LibraryStore.ChapterCatalog.cs` | 16, 20, 23, 24, 25, 32, 44, 50, 90, 101, 113, 127, 160, 164 |
| `src/MangaOrganizer.Server/Storage/PublicationStructure/LibraryStore.ChapterIdentities.cs` | 54, 55, 99, 100, 176, 209, 210 |
| `src/MangaOrganizer.Server/Storage/PublicationStructure/LibraryStore.Editions.cs` | 133, 138, 149, 156, 173 |
| `src/MangaOrganizer.Server/Storage/Reading/LibraryStore.Reader.cs` | 221, 223 |
| `src/MangaOrganizer.Server/Storage/Reading/LibraryStore.ReaderContinuation.cs` | 28, 31, 34, 49, 50, 55, 59, 61, 62, 67, 70, 77, 80, 92, 109, 112, 137, 138, 186 |
| `src/MangaOrganizer.Server/Storage/Reading/LibraryStore.ReaderContinuity.cs` | 30 |
| `tests/foundation_smoke.py` | 1365, 1380, 1624, 1733, 1930, 1932, 1935, 2038, 2041, 2060, 2065, 2068, 2776, 2806, 2810, 2814, 2826, 3018, 3045, 3046, 3050, 3152, 3156, 3166, 3170, 3172, 3178, 3194, 3209, 3237, 3315, 3374, 3400, 3413, 3438, 3439, 3440, 3441, 3442, 3443, 3456, 3458, 3477, 3480, 3486, 3500, 3502, 3534, 3591, 3621, 3753, 3763, 3775, 3780, 3826, 3862, 3866, 3874, 3910, 4541, 5835, 5987, 6114, 6124, 6128, 6463, 6466, 6549, 6555, 6660, 6661, 6663, 6750 |
| `tests/migrations_smoke.py` | 327, 481 |
| `tests/publication_structure_parity.py` | 166 |
| `tests/series_chapter_map.test.mjs` | 5, 11 |

### Staged declaration and active-label cutover

Additive migration 0082 attaches explicit publication assertions to existing canonical chapter references, independent of reading state; withdrawal keeps the ID and marks. Reuse current owner authentication, antiforgery, published group scope, canonical crosswalk and exact label validator. Preview includes a revision bound to work, tuple, candidate references/mappings and current evidence; conflicting tuple scopes are rejected. Full reset clears declarations; triggers invalidate affected cached summaries and migration invalidates old count-based cache once. New declaration UI uses the existing chapter list and explicit preview/confirm. Raw marks no longer create unknown labels from reported count; existing owner historical state/reviewed references remain markable. Active catalog no longer expands provider totals; unfiltered listing collapses proven canonical aliases and searches matching tuples before selecting representatives. Existing tuple/volume consumers remain in place.

Pending: cover reading count/availability consumers, additive summary and provenance, unresolved edition membership and named ordinal handling, complete historical review presentation, E01–E18 qualification, full same-database upgrade regression and test migration. Do not merge or release until integrated; no T02A.

### Staged summary and filter correction

The cover card, details summary and advanced availability filter consume `ReadChapterCountSummary` over `catalog_logical`. The chapter progress denominator is identified canonical chapters, including extras, never the reported count. Availability complete means local identified coverage only; reported scope/completeness unknown. Existing volume/file fallback remains. Per-group advanced coverage evaluation is within the listing snapshot; benchmark before release. Legacy inferred coverage remains indexed evidence, not verified physical boundaries. New declaration fixture failures and correction recorded in progress.md. E01–E18 remain open until all required validation is green.

### Additional acceptance fixtures

Added synthetic E01/E02/E04/E05 examples and manual E08/E12/E13/E18 transitions. A reviewed manifest ordinal is used to place named missing units only when the current/next assets share the manifest and evidence agrees. Identity review now distinguishes active indexed/declared references from retained or history-only references; completion/preference still come from the existing owner-scoped canonical state. No claim of full E01–E18 coverage or green runtime gate yet.

### Integrated smoke follow-up

Native and Docker failures on `abb3306` identified two old fixture expectations: provider-only total as permission to mark a nonexistent chapter, and displaying a reviewed alias rather than its canonical label in an unfiltered multiple-release list. Tests now assert rejection before declaration, successful explicit registration and mark, single canonical row with stable ID and both releases, and continued volume/alias-filtered access plus completion. These revised assertions must pass fresh hosted tests; prior reader-only green CI does not qualify this combined candidate. See progress.md for exact runs and remaining gates.

### Same-database acceptance gate

The new `tests/t01b_qualification.py` workflow builds the exact PR base and candidate and uses one SQLite database. Its state-table comparison excludes derived caches but includes canonical references, aliases, reviewed mappings/exclusions/history, per-owner completion/preferences and physical reading events. It checks actual 0081→0082 upgrade behavior, retained history, explicit declaration withdrawal, duplicate release locations, metadata refresh and root availability. A synthetic owner row tests privacy at the projection layer (the server currently uses one configured owner). The workflow also reports cold/warm broad and selective filter timings on 60 synthetic series; it is not a real-library performance certification. Evidence artifact is partial if an assertion fails. Existing native/Docker/packaging tests remain required. No acceptance case is marked qualified from source inspection.

### Filter candidate-selection optimization

The prior staged filter did a fresh published-group discovery and canonical projection for every series, including those eliminated by metadata or search predicates. Reuse the `published_members` cohort from the listing query, preselect via the identical cheap predicates already required by final results, and materialize selected metrics once per SQL execution. File/volume/page calculations are restricted to the selected groups. Do not prepage, apply coverage-dependent criteria early or cache owner state outside the transaction. The 60-work benchmark compares broad and selective HTTP requests with the exact baseline, reports medians and checks result totals. This is an optimization hypothesis until the hosted test runs; no production-scale or latency threshold claim yet.

### Independent acceptance modes and unresolved edition claims

The dedicated workflow now runs upgrade, focused catalog cases and timing independently after successful builds/diff. E03/E06/E07/E09/E11 get exact summary, API, mapping and release tests; evidence files are separate. The summary counts unresolved edition references by canonical identity if not represented by an active resolved identity, plus unmatched ambiguous tuples, so a competing edition claim cannot silently vanish behind a resolved tuple. This correction does not create additional confirmed publications. Initial gate failed only at documentation whitespace before runtime; fixed. No case qualified until test execution.

### Rendered presentation evidence

Added a validation-only Vite SSR harness rendering the actual existing React components (ReaderFinishTile, LibraryCoverFrame, SeriesStructureOverview), using installed locked dependencies only. It asserts distinct possible/known/unplaced labels, exact decimals, named extras, no phantom terminal label, scoped progress/accessible text, and reported-versus-identified/missing/unavailable/history presentation. The qualification workflow writes the rendered HTML with the built stylesheet and takes a screenshot if Chrome is present. This is component fixture evidence, not an end-to-end browser interaction test of declaration/undo or a comprehensive accessibility review. Those remain unqualified until explicitly exercised.

## Acceptance checkpoint — partial evidence, 2026-12-08

This matrix describes observed intermediate-revision evidence, not a final qualification claim. All rows need review against the final source revision and plan §11.7; an earlier passing fixture is not sufficient to mark the final gate complete.

| Case | Evidence and outstanding requirement |
| --- | --- |
| E01, E02, E04, E05 | Exact label/count/read fixtures in foundation smoke; [non-root Docker on 7ff82f9](https://github.com/desapoint/yomifold-server/actions/runs/48184341708/job/147895307260) passed. Final-source rerun required. |
| E03, E06, E07, E09, E11 | Focused catalog steps passed at 7ff82f9 and 6a7ab24; summary/filter/reader evidence, language and duplicate locations, reset scopes and reviewed mapping. E11 complete handoff/unplaced behavior also depends on foundation and UI checks. |
| E08 | Poplar remote extra/count-shrink/null fixture exists; exact ten-plus-named-bonus count-refresh case and IDs/state across refresh still need explicit evidence. |
| E10 | Foundation decimal terminal fixture tests no invented chapter 8; explicit already-read 6.5 prerequisite still needs assertion. |
| E12 | Same-database exact-state, historical count-only exclusion, reader bytes/mobile IDs and synthetic second-owner isolation passed before alias preview assertion failed. Canonical-anchor fix pending rerun; declaration/undo upgrade sequence unqualified. |
| E13 | Foundation Poplar declaration/remote mark, batch, high label, stale/auth/CSRF and withdrawal fixtures; final rerun required. |
| E14 | Existing reviewed reassignment and mark/override fixtures retained; cross-revision preserved authoritative table rows, post-declaration rescan sequence still unqualified. |
| E15 | Existing Maple/volume fallback fixtures; new upgrade offline/re-add stage not reached after failure. Explicit unreadable versus missing evidence remains open. |
| E16 | Foundation scoped progress/reading-filter assertions include reported-count shrink; final-source and upgraded-state checks pending. |
| E17 | Existing and added catalog/multiple/missing/count filter assertions; full import/draft isolation, pagination and independent filter evidence must be reconciled on final head. |
| E18 | Exact preservation of authoritative rows and derived-cache invalidation at upgrade verified before preview failure. Remaining activation/withdrawal, offline/re-add, repeated operation and rename/cache evidence unqualified. |

[Run 48184605973](https://github.com/desapoint/yomifold-server/actions/runs/48184605973) rendered actual React components and uploaded HTML, screenshot and JSON evidence. Filter latency is a known blocker: median broad query 6.4739 s versus 0.0330 s baseline for 60 synthetic works. Correction `52e6fa9` reuses the exact summary query's prepared statement; [remeasurement and upgrade rerun](https://github.com/desapoint/yomifold-server/actions/runs/48185130516) pending. No new schema beyond 0082, no T02A, no merge.

## Green CI and performance architecture checkpoint — 2026-12-08

All five applicable workflows passed on exact tested head `23e6d92e0e8009754ee45c51932430d093dbf665`; see [progress.md](../progress.md) for run IDs. The cross-revision gate now completed the post-upgrade declaration/withdrawal and offline recovery assertions as well as the prior exact-state comparison. [JSON/UI evidence](https://github.com/desapoint/yomifold-server/actions/runs/48185368819/artifacts/16228493112) uploaded. Prior intermediate failures are historical, not current CI failures.

| Case group | Verified result at tested head / remaining evidence |
| --- | --- |
| E01–E07, E09, E11 | Foundation and focused catalog steps green, including decimal/zero/alias counts, missing fractional labels, translations, resets and reviewed crosswalks, reader gaps and named ordinal fixtures. |
| E12–E14, E16 | Foundation and exact upgrade steps green, including existing mark-only history, preference/conflict preservation, explicit registration/auth/staleness, overrides and metadata shrink. |
| E08, E10 | Related count-refresh and decimal-terminal tests green; exact named-bonus 10→9→null stable-ID/read case and already-read 6.5 prerequisite remain explicit fixture gaps. |
| E15 | Whole-file and volume fallback and offline/re-add passed; explicit unreadable-media classification remains to qualify. |
| E17 | Existing catalog pagination, filters, publication/association and import regressions green; reconcile explicit draft isolation across summary/filter surfaces. |
| E18 | Exact row preservation, derived-cache reset, declaration/withdrawal, rescan, offline/re-add and owner isolation passed; targeted affected-work/owner invalidation and idempotent rename/refresh evidence remains open. |

### Maintained data, not per-filter reconstruction

Prepared SQL reuse has removed most of the initial 196× regression but not all of the additional cost. The latest broad/selective medians are 170.63/128.81 ms vs baseline 34.37/35.43 ms for 60 synthetic groups. Filtering currently calls the canonical summary projection separately for every selected work. Canonical publication evidence is already maintained; availability counts are derived, owner-independent read-model data, not a new source of truth. Prefer indexed maintained summary rows for the published root/group scope, derived from the same projection used for details, reusing the existing work-dependency and snapshot-safety approach in `CoverReadingCache`. Include coverage, mapping, declaration, publication-cohort, metadata and root/reader-availability changes in invalidation; retain existing owner-scoped reading state and do not persist fabricated provider labels. Refresh only dirty groups, never return stale cached metrics as current, validate state preservation and demonstrate benchmark improvements for cold/warm and changed-work scenarios at larger representative scale. No new schema or runtime implementation for this recommendation is included in this documentation checkpoint. This and exact remaining acceptance fixtures keep PR #155 draft despite green CI.

### Maintained availability read model (0083)

Published series/file filters now join a rebuildable SQLite summary keyed by root/group and exact sorted cohort keys/works. Six availability aggregates are shared with the live canonical chapter summary. Existing volume and page filter fallback facts are refreshed in the same snapshot; the page numerator remains separate from reported chapter count. The current report is used only in the existing comparison/ratio policy. Targeted invalidation uses owner-null work events already used for cover reading, plus root role/availability, archive page counts and alignment changes. Owner-only state changes do not invalidate availability. Cold/missing rows are computed from authoritative evidence within the listing snapshot; only misses are transferred to the query, then safely persisted after committing the read transaction if SQLite data_version still matches. Unchanged warm rows are read by indexed joins without per-work canonical reconstruction. The first access after upgrade or mutation can be slower; no eager scan/reindex or new identity store. Details remain live against the same aggregate; import is never persisted in the published cache. Full reset and migration downgrade fixtures clear derived state. Validation and actual timings pending.

### Maintained-summary performance and freshness validation

The updated qualification job compares exact baseline and prior qualified T01B 23e6d92 with candidate on 60 works, plus baseline/candidate at 240 works. Logs/artifacts record first access, five warm medians, selective/complete/file filtering, single dirty work and restart. Verify live details equal the six persisted counts; warm reads retain identical rows; owner-only marks do not invalidate; metadata/declaration/page-count writes invalidate exactly the affected work; repeated declaration is idempotent; no orphan dependencies; offline/re-add refresh; persisted rows survive restart. A conservative synthetic warm broad ceiling (max of twice baseline or baseline + 40 ms) and improvement over prior 60-work T01B are explicit engineering gates, not an approved production SLA. 0083 remains unshipped; include explicit dependency cleanup to cover legacy connections regardless of FK enforcement. No results claimed until hosted tests pass.

## Verified maintained-summary performance checkpoint

Source `bdb6c37f50bdd29b0116116313e488d09d6b706a` passed the [expanded qualification workflow](https://github.com/desapoint/yomifold-server/actions/runs/48191440422) and [evidence artifact](https://github.com/desapoint/yomifold-server/actions/runs/48191440422/artifacts/16230468859). Same-database upgrade to 0083 preserved all authoritative rows, reader bytes/mobile IDs and private owner state. Live detail and persisted count equality, root availability transitions, focused catalog, owner-only mark isolation, metadata/declaration/page invalidation, idempotent declaration, stable paging and restart reuse were verified. Exactly 59/239 unrelated summary rows remained byte-for-byte unchanged after affected-work mutations at 60/240 works. No orphan dependency rows or owner-state columns.

| Warm median HTTP query (ms) | Main, 60 | Previous T01B, 60 | Maintained, 60 | Main, 240 | Maintained, 240 |
| --- | ---: | ---: | ---: | ---: | ---: |
| Broad count | 33.576 | 152.853 | 14.293 | 43.639 | 24.647 |
| Selective count | 32.751 | 108.516 | 15.916 | 52.441 | 42.308 |
| Complete availability | 32.263 | 142.445 | 14.137 | 44.385 | 24.435 |
| Files | 36.020 | 142.308 | 14.548 | 46.873 | 26.255 |

Cold population 117.437/247.036 ms; one dirty work 68.518/71.214 ms; first request after restart 46.182/57.860 ms. The maintenance model trades the first access cost for indexed warm reads; 57.4%/43.5% broad median improvement over main, 90.6% over prior T01B at 60 works. All benchmark assertions passed. The fixture is synthetic, not a production latency SLA or worst-case claim. First-call and tail timings remain relevant. Further exact acceptance fixtures and final native/release validation remain open as tracked in progress.md; do not merge or begin T02A.

### Final five exact fixtures

Extended the existing foundation and qualification modes with E08/E10/E15/E17/E18 exact scenarios and evidence, not another suite. E08 compares the entire canonical ID/completion/preference map across 10→9→null metadata changes. E10 completes the actual fractional archive before next/ending assertions. E15 uses a valid archive without supported image entries and confirms the scanner's persisted zero page count plus real reader rejection, then requires owned-but-unavailable live and maintained metrics. E17 stages real import metadata and coverage in a group with published chapters, checking published details/catalog and both maintained filter consumers. E18 renames the sole physical location of a reviewed chapter and checks content bytes, checkpoint, chapter state, availability and repeated scan. Existing green CI does not qualify these new assertions; the E15 readable predicate may require a narrow correction. No production changes in this test commit.

### E15 source-confirmed correction (0084)

The existing scanner records zero supported page entries separately from an uninspected NULL page count; the catalog and reader sequence previously ignored this evidence. Both now reuse a shared location predicate excluding only known zero-page assets and offline roots (retaining existing format support and NULL behavior). Ownership, canonical evidence, physical locations and progress remain intact; no extra archive inspection is introduced. 0084 preserves prior migrations and invalidates both derived caches on page-count changes; only derived rows are cleared. E15 asserts actual reader rejection, known unavailable versus missing, cached/live counts and no invalid next handoff. Full hosted validation pending; unreadable data without stored evidence is not newly certified readable by this change.

E17 fixture contract clarification: actual pending coverage is read through the intake review `/coverage` API; the unpublished ordinary catalog/details retain raw indexed evidence. The new assertion requires the staged chapter 42 in review, indexed chapter 11 in the intake catalog, and neither in the published catalog/maintained summary. This follows existing StageImportCoverage/GroupCoverage boundaries rather than requiring draft edits to become authoritative chapters. No production change.

Runtime evidence: test-only 89b8fbe failed the E15 count assertion; source e169119 passed those exact live/cached counts but stopped at the omitted `missing=false` JSON field (LibraryChapter uses WhenWritingDefault). Assert zero readable releases and absent/false Missing, matching the existing compatible DTO. E08 and E18 passed on both revisions; benchmark and actual UI steps passed. E15 next/filter and E17 draft isolation are still pending a fresh run.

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

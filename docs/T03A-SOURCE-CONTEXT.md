# T03A1 — indexed source and folder-context foundation

Owner specification: revised plan §5.1–5.6, §11.8 D01–D16. Exact merged T02 baseline `9484aa861964bbfcd3237b97718b8cd1ded9aea4` (PR #165). This first independently testable slice is additive and offline. It is **not** all of T03A or a matching engine.

## Existing ownership and impact inventory

| Responsibility | Existing owner / writer | This slice |
| --- | --- | --- |
| Root and file identity | library_root, library_folder, library_file; LibraryStore scan staging/publish and managed moves | Reuse exact root and location IDs; preserve raw indexed paths as historical snapshots. |
| Content | library_content SHA-256; LibraryFileHasher | Reference observed content identity and digest as historical values, keep path context separate. No media reads. |
| Grouping | SeriesSuggestions, LibraryStore.FolderChapters, IntakeGrouping, library_file.series_key | Record legacy selected key/title with provenance, not a confirmed candidate. No grouping changes. |
| Review | file_association_review, content_metadata, series_metadata_binding, canonical mappings, import drafts | Capture presence of exact existing location/content review; never reinterpret it as a new decision. Existing tables remain authoritative. |
| Canonical chapters/coverage, reading, reader spans | content_chapter, inferred_volume_chapters, edition manifests, canonical_chapter and crosswalk/state, reading_progress, reader_chapter_alignment, yomi_chapter_slice | Untouched; fuller legacy provenance and typed observations in follow-up T03A2. |
| Backup and reset | DatabaseMigrations/UpgradeBackup, LibraryStore.Reset, FullReset, ImportReset | Existing migration backup transaction; selected catalog/full reset removes new context and snapshots; import reset leaves raw historical context but exact current view excludes changed hints/review or refresh pending. |
| Access | Existing owner/root/visibility services | Internal SQL contract only; no new routes, no reader-token exposure. All callers must enforce their root/visibility scope. |

## Physical schema and contract

Migration 0085 creates two actual populated storage tables, plus a query view. `structure_folder_context` stores root-local ID, original path and parent path, raw component, provenance and completeness. Its parent FK is root-qualified, equality is exact BINARY (the same as indexed relative paths), and the indexed child lookup is `root_id,parent_path`. No case-insensitive deduplication: on Windows use the existing scanner's spelling and path identity; on case-sensitive filesystems preserve distinct siblings. No proof of folder move continuity is asserted. Loose image release path names are directories themselves; archives point to their containing folder. The migration only knows indexed path prefixes and configured roots, so completeness is **unknown**, even when the prior scan was successful. Actual archive directories are a separate future subject.

`structure_path_snapshot` stores exact legacy path/stat/content/title/hint/scan inputs and the exact file-review existence as observed at migration; the revision key is root + historical location ID + revision. No confirmed work required. Old content ID and digest are snapshot values, not live associations; nullable live file FK permits historical retention when a location disappears. Current lookup joins the actual file, root and content, matches all captured projection facts and excludes stale or superseded revisions and refresh-pending files. It does not claim a current archive extraction or readable availability. Unresolved lexical paths retain raw text without an invented directory link; none of the migration strings are used to open files. The migration has one transactional backfill proportional to indexed path components, deduplicates directory prefixes, and uses no media or network access. T03C measures larger workloads and indexes before declaring storage qualification complete.

Example scoped queries (internal SQL, bind parameters, authorize root first):

```sql
SELECT id, raw_component, completeness
FROM structure_folder_context
WHERE root_id = $root AND parent_path = $parent
ORDER BY relative_path LIMIT $limit;

SELECT relative_path, legacy_volume_hint, legacy_chapter_hint, source, path_state
FROM structure_current_path_snapshot
WHERE root_id = $root AND location_id = $file;

SELECT id, revision, relative_path, observed_content_id
FROM structure_path_snapshot
WHERE root_id = $root AND location_id = $file
ORDER BY revision DESC LIMIT $limit;
```

History is retained on ordinary scan deletion/rename and hidden from the current view after change, or root unconfiguration; catalog/full reset explicitly clears historical source/context for the selected roots/all roots respectively, with existing reset backups. These records are not another catalog. T05 introduces the ongoing source publication/invalidation writer and directory revision lifecycle; until then, new or changed paths are pending evidence, not false completed extraction.

## Reuse-first complexity gate (owner-directed, applies to T03 and subsequent publication work)

The goal is the same approved behavior with the fewest independent representations, writers and reconciliation paths. Keep the revised owner plan and its D01–D16 and downstream acceptance cases authoritative; the suggested class/table names are not a requirement to create them all. This gate does not remove functionality, reduce evidence quality or authorize a rewrite. T03A1 is already in progress: preserve its independently testable offline migration scope and qualify it; review its two tables/view against existing inventory ownership before merge, and apply the gate before T03A2/T03B introduces more storage. Any necessary production refactor is a separate behavior-preserving PR, not part of this documentation change or mixed into a functional migration.

### Findings and decisions to validate

| Area | Existing implementation and simplification requirement |
| --- | --- |
| Parser | `ReleaseNameParser`, `BookNumbers` and `SeriesSuggestions` already implement the shared grammar. Scan staging currently calls several entry points that can reparse the same name. Reuse a parsed result for identical input **and context**; keep distinct contexts, diagnostics, compatibility projections and reviewed semantics. Measure invocation count, allocations and scan cost; consolidate only with all parser and consumer regressions green. |
| Source/context | `library_file`, `library_root`, `library_folder`, `library_content` own current inventory, locations, roles and hashes. 0085's root-qualified folder hierarchy and historical path snapshots have distinct historical/unassociated-context purposes; they are not a new live inventory. Verify that duplicated fields are necessary for historical provenance/currentness, not a second authoritative copy. Do not require work assignment for raw evidence. |
| Evidence and review | Inventory existing `content_chapter`, `inferred_volume_chapters`, `edition_volume_manifest`, `chapter_volume_link`, `series_release_metadata`, `canonical_chapter`, `canonical_chapter_mapping`, `chapter_automatic_mapping`, `chapter_mapping_history`, exclusions and import/review records. Reuse or extend them where semantics and lifecycle match. Preserve unassociated observations, multiple competing candidates, provenance, explicit locks/clears, reviewed decisions and undo/history. Separate intrinsically content-scoped evidence from location/root/association-scoped facts. Do not collapse conflicting evidence or invent canonical chapters. |
| Archive discovery | Evolve or delegate the existing `VolumeChapterDetection` and shared `ArchivePages`/loose-image/ComicInfo access rather than maintaining parallel detectors. The legacy single-volume gate and all-or-nothing range/folder agreement are known limitations; remove them only in the qualified functional discovery slice. One typed result should express observations, independent scopes, diagnostics, validated spans and unresolved regions; do not infer boundaries from counts or split physical media. |
| Reader and catalog | Reuse `reader_chapter_alignment`, `yomi_chapter_slice`, existing ordered reader manifests and canonical coverage/count projections. Persist validated spans once; later serve catalog requests from indexed evidence, with full-file fallback and preserved legacy public IDs/revisions. No new reader/catalog or mobile-specific truth. Extend existing review and API contracts only as needed. |
| Invalidation and CI | Reuse existing work-scoped invalidation and qualification infrastructure where safe. Document dependencies, exact invalidation inputs and ownership before adding triggers, caches or workflows. Consolidate repeated fixture/setup code only when independent upgrade/platform gates and test evidence remain intact. |

### Required implementation checkpoints

1. **Before additional schema:** add a concise responsibility/ownership matrix for every proposed record and writer: required behavior/acceptance case, existing candidate, reuse/extend/new/defer decision, why simpler reuse is insufficient, scope/key, lifecycle/retention, indexes and invalidation, migration/reset/restore/visibility impact and tests. Apply it to 0085 as well as proposed T03A2/T03B tables. Prefer a small number of durable responsibilities (extraction status, source observations/candidates and reviews, validated spans, stable slice identity) implemented using existing entities where appropriate. This is not a fixed table cap; separate storage is warranted when required for integrity, provenance, history or queryability. Do not add one table or service per conceptual plan type by default.
2. **Parser consolidation:** make a separate small parity PR to pass/reuse parsed results and remove proven redundant interpretation; do not block the already-started offline T03A1 qualification or rewrite working grammar. Complete the ownership review before T03A2 and schedule parse-result reuse before adding duplicate scan-time parsing/persistence. Measure before/after on identical synthetic fixtures; preserve unknown/ambiguous outputs and raw observations.
3. **Discovery and reader:** favor a basic safe inspection path for ordinary standalone releases and flat archives, richer discovery only where supported evidence exists. No blanket skipping of eligible assets; cache unchanged intrinsic observations by valid content/extractor/manifest identity. Reuse the existing ordered page manifest, verified alignment and slice delivery. Defer speculative OCR, nested archive recursion, perceptual automatic matching and unsupported navigation until separately justified/approved; retain the owner's qualified format and evidence requirements.
4. **Acceptance:** retain all existing T01B/T02 parser/consumer/upgrade tests, including the 98 audit assertions, 44 generated CBZ fixtures and nine historical cases, and all required T03 D01–D16 and later gates. Compare identities, exact labels, reviewed coverage, counts, progress/preferences, public IDs, page bytes/revisions, authorization, naming, reset/restore and unchanged-rescan behavior. Benchmark the same workload and report actual timings, allocations, DB growth, schema/production-code delta and archive-open counts as relevant. Do not claim unexecuted tests or estimated savings as measured. If a proposed reduction changes behavior or weakens safeguards, reject it or seek explicit owner approval.
5. **Delivery:** use the existing modular monolith, SQLite, shared backend, partial store and established folder layout; no speculative DI/repository framework, microservices, second database, empty classes or parallel catalog. Each change must have a named consumer and acceptance test. Keep docs, behavior-preserving refactors and functional changes independently reviewable; record decisions and actual CI in `progress.md`, do not merge without owner authorization.

The December 9 audit found a roughly fourfold increase in the parser/discovery source footprint since the original baseline and repeated parser entry points; this warrants measurement, not an arbitrary line-count target. The estimated 25–40% opportunity in remaining publication work is an unverified planning hypothesis, not a delivery promise or a reason to remove tests. Prefer demonstrated reductions in duplicate representations, invocations, archive reads, writers and maintenance obligations while preserving the full approved result.

## Scope of next work

T03A2: typed extraction/observation storage and production read/write adapters, actual legacy coverage/edition/alias/draft provenance, scoped revision and payload validation (D01/D03/D06), without changing canonical mappings or scan decisions. T03B: competing groups, candidate dependencies/lookup keys, versioned review history. T03C: actual merged-T02 upgrade, API/reader parity, lifecycle/reset/restore, root/visibility and bounded query performance. Existing T02 tests remain unchanged except the synthetic schema-downgrade helper must also remove 0085 before simulating old versions. New migration fixture verifies offline indexed paths, case distinctions, duplicate content with independent contexts and review, loose images, malformed path retention, stale/removed scope, FK, indexed children, backup and replay. This is a subset of D02/D03/D06/D12/D13/D15/D16, not all D gates.

Hosted Windows/Linux migrations and foundation are required; no test is considered passed until execution. No private inventory or filenames committed.

### T03A2 ownership and first implementation slice

| Responsibility | Decision and scope | Lifecycle and validation |
| --- | --- | --- |
| Indexed path and folder context | Reuse 0085. Read the latest exact snapshot using the configured root and file ID. Keep the existing live inventory authoritative. | Existing path, hash, index, review and revision checks gate reads and writes. Historical records remain available in 0085 after a move. |
| Legacy coverage, edition membership, aliases and drafts | Project the existing content coverage, inference, edition manifests, reviewed and automatic mappings, volume links and intake coverage through a scoped read. Keep their separate provenance and applicability. | Join by exact content, work or root/file as appropriate. Unassigned files still have source context. A draft is visible only at its original indexed location. No copied coverage or second writer. |
| Extracted archive observations | Use one record per immutable content identity, extractor revision and ordered-page revision. Store the typed observations and extraction outcome together. Existing scan hints cannot represent partial extraction or preserve competing folder labels. | The extractor supplies a digest of the inspected bytes. The write validates it against the current root, file, content and location revision. Accept identical retries and reject a changed payload for an already recorded extraction. Shared bytes reuse intrinsic observations across current locations. Catalog reset preserves intrinsic observations. Full reset clears them. |
| Candidate reconciliation and reader ranges | Continue through T03B and the later discovery and reader slices. Reuse the current catalog, alignment and slice writers. | This slice does not publish new scan projections, select canonical chapters, infer bounds from totals or expose evidence to reader clients. |

The separate parser-reuse PR exercises the naming path. This slice can start from the same baseline because the storage adapter consumes the existing typed observation model and does not add scan-time parsing.

### T03B ownership

| Responsibility | Decision and scope | Lifecycle and validation |
| --- | --- | --- |
| Competing candidates | Store one immutable, typed proposal per generation of a root, indexed location and group. A proposal can exist before work assignment. Canonical coverage, published chapter IDs and reader slices continue to use their existing writers. | Each generation names its exact path snapshot and the snapshots, legacy projections or archive extraction revisions used to produce it. Changes make the proposal stale while retaining history. |
| Candidate and dependency lookup | Store derived index keys for the latest generation of each proposal. Candidate keys use the existing publication label rules and preserve numbering scope. Dependency keys are exact indexed location IDs. | Replace superseded keys in the proposal write transaction and keep the versioned proposal payload. Root-qualified lookups use bounded keyset pages. The source snapshot, dependencies and latest generation are checked before a candidate is returned or reviewed. |
| Review history | Record versioned candidate decisions in a separate append-only log. Existing canonical mapping history continues to record decisions about canonical chapter links. | Select, lock, unlock, clear and undo use optimistic review versions and idempotent operation IDs. A newer proposal can display a previous decision with its original generation. Applying it to the new proposal requires an explicit review. |
| Reset and restore | Add the candidate history to the existing catalog and full reset owners. Use the existing database snapshot and restore implementation. | A scoped catalog reset clears only the selected roots' proposal history and indexes. Exact archive observations follow the existing content lifecycle. |

### T03C qualification

The T03 consumer job builds exact merged T02 `9484aa861964bbfcd3237b97718b8cd1ded9aea4` and upgrades the same indexed library from schema 84 to 88. It verifies the backup, then compares inventory, reviewed coverage, public reader IDs, chapter preferences, reading progress, page revisions and bytes, and unchanged-scan counters. A rename retains source history and removes the moved source from current lookup. Owner and reader requests still respect root and authorization boundaries. The same workflow retains the separate pre-T02A historical fixture.

The native evidence fixture prepares decisions in two roots, restarts with a root offline, and exercises the production catalog and full reset services. It verifies the actual maintenance backup hashes and opens an offline copy to recover the original proposal generations and decisions. The fixture measures indexed candidate pages at 40 and 240 groups, verifies every group appears exactly once, and checks that both lookup keys use `structure_candidate_lookup_key`. These synthetic measurements characterize the fixtures. Scan-time extraction and real-library performance belong to later stages.

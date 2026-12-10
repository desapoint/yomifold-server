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

## Scope of next work

T03A2: typed extraction/observation storage and production read/write adapters, actual legacy coverage/edition/alias/draft provenance, scoped revision and payload validation (D01/D03/D06), without changing canonical mappings or scan decisions. T03B: competing groups, candidate dependencies/lookup keys, versioned review history. T03C: actual merged-T02 upgrade, API/reader parity, lifecycle/reset/restore, root/visibility and bounded query performance. Existing T02 tests remain unchanged except the synthetic schema-downgrade helper must also remove 0085 before simulating old versions. New migration fixture verifies offline indexed paths, case distinctions, duplicate content with independent contexts and review, loose images, malformed path retention, stale/removed scope, FK, indexed children, backup and replay. This is a subset of D02/D03/D06/D12/D13/D15/D16, not all D gates.

Hosted Windows/Linux migrations and foundation are required; no test is considered passed until execution. No private inventory or filenames committed.

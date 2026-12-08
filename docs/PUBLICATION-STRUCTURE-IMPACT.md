# Publication structure — Phase 0.1 impact and relocation manifest

Date: 2026-12-08. Plan: owner-provided plan.md, sections 2.3.4, 11.6, 12.1 and 13.

## Baseline and scope

- Main: `c39209ce3ef4fe1b0bf77ac4b6f13a82c0e66218`, matches the plan.
- Stacked base: PR #148, `87216f86e8d2d3863ce87f3ba8aa59658513b13b` (`fix/metadata-provider-refactor-completion`), validated by existing hosted CI. Its provider/metadata changes are not part of this slice.
- Latest migration: 0081; no migration, package, API, namespace, C# behavior, media or client changes are authorized.
- PR #148 already introduced frontend test execution and nested-source packaging rules; retain them. It has moved release metadata to `Library/Metadata/Publication/` and shared ComicInfo XML parsing to `Media/Formats/ComicInfo/`. Record these as existing paths for later planning rather than moving them again now.

## Exact three-file move manifest

All paths relative to `src/MangaOrganizer.Server/`. Git blobs are identical on main and the stacked baseline.

| Old path | New path | Original Git blob |
| --- | --- | --- |
| BookNumbers.cs | PublicationStructure/Parsing/BookNumbers.cs | ac5ac094a00efee312029cc2100b835162d5f1ae |
| SeriesSuggestions.cs | PublicationStructure/Parsing/SeriesSuggestions.cs | 431940ae67919da5966c85e2df86ca2aa8438737 |
| VolumeChapterDetection.cs | PublicationStructure/Discovery/Archives/VolumeChapterDetection.cs | 5a3568af70a1a6807593251aa14d7fc6a550fcf3 |

## Checked consumer and build impact (first slice)

| Existing consumer / boundary | Dependency and parity |
| --- | --- |
| LibraryStore.cs (scan staging) | BookNumbers.FromPath; SeriesSuggestions.CandidateTitle, Key, NumberedCreatorRelease, ChapterForSelectedTitle and FolderChapterName. No scan hint or grouping changes. |
| LibraryStore.FolderChapters.cs | SeriesSuggestions.Key and Normalize registered as SQLite functions. Preserve keys and normalization. |
| LibraryStore.IntakeNumbering.cs | SeriesSuggestions.GroupedChapter. Preserve reviewed grouping and numbering. |
| LibraryStore.FileCoverage.cs | BookNumbers.IsNumber, FromPath and SeriesSuggestions.ChapterForKnownTitles. Preserve current association behavior. |
| LibraryFileHasher.cs / LibraryStore.Hashes.cs | Existing conditional archive inference via VolumeChapterDetection.Read; no change to hashing, cache or checkpoint policy. |
| LibraryStore.Covers.cs | ArchiveCoverOrder.ForFile and First (defined in BookNumbers.cs). Preserve cover selection. |
| BookReader.Continuity.cs | VolumeChapterDetection.ReadChapterFolder and ReadFolders. Preserve existing manifest spans, selection and page order. |
| LibraryStore.ChapterIdentities.cs | BookNumbers.IsNumber. Preserve chapter identity classification. |
| YomiReadingEndpoints.cs | BookNumbers.SortKey. Preserve catalog ordering, virtual slices and routes. |
| Shared ArchivePages.cs, cover/media access | Existing decoder/order/filter behavior remains unchanged. |
| Server csproj | Microsoft.NET.Sdk.Web default recursive Compile glob; no explicit source-file links for these types. Migration resource glob unchanged. |
| tests/provider_scheduling/ProviderSchedulingSmoke.csproj | Explicit links are provider sources, not the moved files. |
| Dockerfile / .dockerignore | COPY server directory recursively; add narrow PublicationStructure/**/*.cs allowlist, retaining existing allowlist. |
| Foundation, migrations and release workflows | Existing src/** filters cover both old and new paths. Existing frontend test and metadata architecture checks remain enabled. Release planner includes src/. |
| Existing smoke suites | verify_volume_chapters, verify_archive_chapter_folders, verify_folder_chapters, verify_coverage_suggestions, verify_chapter_crosswalk, verify_chapter_work_rename, verify_reader_continuation, verify_yomi_reading, verify_scan_checkpoints, migration smoke; preserve all current expectations. |

This is the first-slice impact inventory, not an exhaustive consumer map for future functional phases. GitHub code search returned no results for these identifiers; the above call sites were inspected directly. A local clone and .NET/Docker runtime were unavailable; the dedicated hosted parity workflow subsequently passed the tracked-path and Git whitespace checks and same-fixture semantic comparison. The inventory is not a complete consumer map for subsequent phases.

## Baseline CI evidence (existing, not re-executed locally)

- Main: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48003613503), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48003613430), [release](https://github.com/desapoint/yomifold-server/actions/runs/48003613423), all successful.
- Stacked base: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48086568747), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48086568764), [release](https://github.com/desapoint/yomifold-server/actions/runs/48086569304), all successful. Foundation native Windows/Linux steps include Node frontend tests, architecture checks, provider scheduler, locked restore, publish and foundation smoke. Docker smoke passed; both migration jobs passed. Release packaging passed; publication skipped on PR as expected.

Do not begin the next slice until RF01–RF09 evidence is recorded and the new PR's checks pass.

## Post-move qualification follow-up

The regular foundation, migration and release workflows passed at `adab996293b2cba00bc22a552de498affba46b40`. See [progress](../progress.md) for the run links. The additional `tests/publication_structure_parity.py` / `publication-structure-parity.yml` gate addresses the outstanding tracked-path and same-database cross-revision checks. It reuses the existing scan checkpoint fixture with a candidate executable for restart. All four workflows passed at `77b1cb34257f724a1307e6f0eb0de2fb5be2caf6`. [Publication structure parity](https://github.com/desapoint/yomifold-server/actions/runs/48123787918) ([job log](https://github.com/desapoint/yomifold-server/actions/runs/48123787918/job/147681193165)) logs confirm RF01/RF08 and RF09 assertions ran successfully. The production C# moves remain byte-identical. See [progress](../progress.md) for the final validation evidence and next-slice handoff.

## Phase 0.2 — scanning and indexing relocation

Date: 2026-12-08. Plan sections 2.3.1–2.3.4, 11.6 and 12.1. Main is now `93c1b0319c804c853b7b74efd99f9be4a91ff8d2` (PR #148 merged). PR #149 was retargeted to main and its head `ca61396cc7f47707dacfe4ceeac6cae3531622b2` passed all four workflows. Phase 0.2 is stacked on that exact qualified head, not on an unqualified build or a divergent main.

### Exact six-file move manifest

Paths relative to `src/MangaOrganizer.Server/`. Original blobs verified at the selected head.

| Old path | New path | Original Git blob |
| --- | --- | --- |
| LibraryScanner.cs | Scanning/LibraryScanner.cs | 1c7609110247f86f68ec224bc10c88c2dc8a1051 |
| LibraryScanQueue.cs | Scanning/LibraryScanQueue.cs | 5bc9341af52766f7da7c5d878b8591142c87c76f |
| LibraryFileHasher.cs | Scanning/LibraryFileHasher.cs | a9f8bebf0a9369525477edd27f24ea07e1973fc2 |
| ScanProgress.cs | Scanning/ScanProgress.cs | 3bfcf764224c91d6ea00d39834e845fcc2a14365 |
| LibraryStore.Hashes.cs | Storage/Scanning/LibraryStore.Hashes.cs | 28b50af144c12993ffe6d86580b8fbdd4814c346 |
| LibraryStore.ScanCheckpoint.cs | Storage/Scanning/LibraryStore.ScanCheckpoint.cs | c248fe927df520fcd76c8f00cb015fc90220b3f4 |

### Consumer and build impact

| Existing consumer / boundary | Dependency and preserved behavior |
| --- | --- |
| Program.cs | LibraryScanner.ReadRoots, NormalizeRoot; LibraryScanQueue singleton and hosted service registration. |
| LibraryEndpoints.cs | LibraryScanQueue.Status, queue and scan-control routes. Preserve JSON snapshots and authorization. |
| LibraryStore.cs | LibraryRoot scan snapshots, Refresh, StageFiles, PublishScan, StageHashes, ReadScanPlan and SaveScanCheckpoint. Leave mixed methods in place; preserve partial relationship and scan publication. |
| LibraryScanner / LibraryFileFact | Existing media extension allowlist, root/path normalization, containment and enumeration. |
| LibraryScanQueue | Existing channel, active work, persisted paused state, cancellation and error handling. |
| LibraryFileHasher / IndexedDigest | RegularFile validation, SHA-256, scan stamps, cached evidence and existing VolumeChapterDetection/ArchivePages access. |
| ScanProgress / ScanSnapshot | Existing phase, counters, timing, requested action, serialized progress and checkpoint state. |
| LibraryStore.Hashes | Existing temp tables, reuse, cancellation transaction semantics, loose image hashing and archive discovery. |
| LibraryStore.ScanCheckpoint | Existing serialized snapshot, file plan, digests and paused/stopped transitions. |
| LibraryStore.Covers.cs | ScanProgress during StageCovers. |
| ManagedFileOperations.cs, RegularFile.cs, MediaFiles.cs, FolderBrowser.cs | Shared path containment, root/directory and file validation. Keep existing behavior and names. |
| Server SDK project and provider scheduling test project | Recursive C# compile; no explicit linked scan source paths in the inspected projects. SQL resources, dependency locks and migrations unchanged. |
| Dockerfile and release packaging | Recursive server COPY; add Scanning/**/*.cs and Storage/Scanning/**/*.cs to the Docker context. Existing workflow src/** filters cover moves. |
| Existing CI tests | Reuse native and Docker foundation smoke, migrations, frontend/build, release packaging and cross-revision parity; no new test implementation or skipped expectations. The parity workflow checks exact renames, old paths, unchanged database/rescan and rename, and resumes a baseline-created checkpoint on the candidate. |

The repository instructions and previously reviewed required reference/architecture documents were rechecked against their pinned blobs: README, REFERENCES, upstream audit, feature matrix, selection, extensions, file organization, implementation decisions, remote reading, reading continuity and release identity remain unchanged. The impact table is a focused set of directly inspected consumers, not an exhaustive local search. The inherited hosted Git path audit checks active path references; local clone and SDK/Docker execution remain unavailable.

### Qualified baseline and candidate validation

- [Foundation](https://github.com/desapoint/yomifold-server/actions/runs/48126288761), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48126289217), [release](https://github.com/desapoint/yomifold-server/actions/runs/48126288717), [parity](https://github.com/desapoint/yomifold-server/actions/runs/48126288850): all passed on the selected Phase 0.1 head after retargeting. Thirteen applicable jobs passed and release publication was skipped.
- Reuse `tests/publication_structure_parity.py` and its existing workflow without changing fixtures or expectations; the new branch name matches the workflow's structural-refactor guard. Candidate RF01–RF09 hosted validation passed at `f33dfa521558d8dfa7f00f4fe27f7de0f9509068`.
- No changes to the earlier publication parsing/discovery source paths, namespace, API, schema, media, provider modules or client.

Phase 0.2 qualification: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48130099234), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48130099227), [release](https://github.com/desapoint/yomifold-server/actions/runs/48130099220), [cross-revision parity](https://github.com/desapoint/yomifold-server/actions/runs/48130099229) all succeeded. The [parity log](https://github.com/desapoint/yomifold-server/actions/runs/48130099229/job/147703646329) verifies RF01/RF08 and RF09, including baseline checkpoint resume. See the progress ledger for the final handoff.

## Phase 0.3 — publication persistence relocation

Date: 2026-12-08. Plan sections 2.3.1–2.3.4, 11.6 and 12.1. Qualified Phase 0.2 revision: `f33dfa521558d8dfa7f00f4fe27f7de0f9509068` (PR #150). The selected stacked base `ab18e36b4f14a19b8c2c1bc52d9527e374eb9faf` differs only by the three documentation files recording successful qualification. All production and test sources are unchanged from the validated revision.

### Exact eight-file move manifest

Paths relative to `src/MangaOrganizer.Server/`.

| Old path | New path | Original Git blob |
| --- | --- | --- |
| LibraryStore.ChapterIdentities.cs | Storage/PublicationStructure/LibraryStore.ChapterIdentities.cs | 9afaef2a861829360bdc0bf8aaa021a5f3bd4a2d |
| LibraryStore.CanonicalChapterState.cs | Storage/PublicationStructure/LibraryStore.CanonicalChapterState.cs | 8348a0a4c2674b8bc3f3bc37fad96776e21ffac8 |
| LibraryStore.WorkIdentity.cs | Storage/PublicationStructure/LibraryStore.WorkIdentity.cs | 0594697982ca5e48f4daadafd0bdcc3b06c39b3d |
| LibraryStore.ChapterCatalog.cs | Storage/PublicationStructure/LibraryStore.ChapterCatalog.cs | def92bbd3480a1249336b9e118ce848a61f0927c |
| LibraryStore.FileCoverage.cs | Storage/PublicationStructure/LibraryStore.FileCoverage.cs | 25354a22428bf9bc6bff9d7b48caa0ccdfb2b701 |
| LibraryStore.Editions.cs | Storage/PublicationStructure/LibraryStore.Editions.cs | 1894f08db888de8e88aa4fd36ddcc8568d474c6b |
| LibraryStore.FolderChapters.cs | Storage/PublicationStructure/LibraryStore.FolderChapters.cs | 91ea31bf1e1da14da7c25f8d3e9189713d5012ef |
| LibraryStore.SeriesChapterMap.cs | Storage/PublicationStructure/LibraryStore.SeriesChapterMap.cs | 25588029a801c7ce9f22b70c8b8d1ca11f6579c9 |

### Current-HEAD exception

The ninth plan-listed file, originally `LibraryStore.ReleaseMetadata.cs`, was relocated by PR #148 to `Library/Metadata/Publication/LibraryStore.ReleaseMetadata.cs` (blob `9bf096299f5f1113ec6a4357d3e01f4ddb1da539`). It stores title/summary metadata through existing series metadata bindings, and the established metadata architecture test scans the Library/Metadata tree. Retain it there, with `PublicationSummaryRefresh.cs`, rather than undo the qualified metadata organization or duplicate it. This follows plan section 2.3.2's current-HEAD exception rule. No changes to either file or to metadata architecture checks.

### Consumer and build impact

| Existing consumer / boundary | Dependency and preserved behavior |
| --- | --- |
| ChapterEditionEndpoints.cs | Reads chapter identities/catalog/releases/editions; previews and saves crosswalks, completion, preferences, reviewed volume assignments and edition manifests. HTTP routes/authorization and normalization remain unchanged. |
| LibraryStore.cs | FileCoverage, SuggestFileCoverage, InheritFileVolumes, ReadChapterVolumes, StageReviewedFirstChapters, StageFolderChapters, CarryRenamedWorkIdentities and RecordChapterIdentities. Preserve scan publication and renamed-work mapping behavior. |
| DatabaseMigrations.cs | Existing RecordLegacyChapterIdentities, RecordChapterIdentities and MigrateCanonicalReadingState callbacks in migrations 0036, 0055, 0072, 0074 and 0081. No migration or applied SQL checksum changes. |
| LibraryStore.Reader.cs | FileCoverage, InheritFileVolumes, ReadChapterVolumes, ReadChapterReleases and ReadVolumeReleases. Preserve reading release selection and resume. |
| LibraryStore.IntakeGrouping.cs | RecordChapterIdentities after reviewed grouping; existing transaction boundaries unchanged. |
| ChapterIdentities / CanonicalChapterState / WorkIdentity | Canonical references, preview revisions, completions/preferences, equivalence and rename carryover remain identical. |
| ChapterCatalog / FileCoverage / Editions / FolderChapters / SeriesChapterMap | Existing indexed catalog SQL, review revisions, edition manifests, folder staging and reviewed volume links remain byte-identical. No count semantics or parser change. |
| Existing release title/summary metadata | ChapterEditionEndpoints retains ReadReleaseMetadata and SaveReleaseMetadata calls; the previously organized metadata partial is unchanged. |
| Server SDK and test projects | Recursive SDK compilation, existing partial namespace and assembly; inspected provider test links do not reference moved sources. Migration resources unchanged. |
| Dockerfile / workflows | Existing recursive COPY and src/** path filters; add only Storage/PublicationStructure/**/*.cs allowlist. |
| Qualification | Reuse existing native/Docker foundation, migration, frontend, release and cross-revision parity tests unchanged. Existing RF09 covers IDs, reviewed state, virtual pages, cache reuse and checkpoint resume. |

The current AGENTS instructions and plan boundaries were rechecked; the required reference documents were reviewed in the preceding slices. The directly inspected consumer map is focused, not an exhaustive local source search. Hosted RF08 checks old paths and whitespace; local clone, SDK and Docker execution remain unavailable.

### Baseline and candidate validation

- Phase 0.2 CI at `f33dfa5`: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48130099234), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48130099227), [release](https://github.com/desapoint/yomifold-server/actions/runs/48130099220), [parity](https://github.com/desapoint/yomifold-server/actions/runs/48130099229). All 13 applicable jobs passed; publication skipped. Base handoff commit is documentation-only.
- Candidate RF01–RF09 hosted qualification pending. No later functional or structural slice included.

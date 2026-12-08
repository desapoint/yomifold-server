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
- Candidate RF01–RF09 hosted qualification passed at `28088b706069546aaaece09e554749d04d7acaa2`: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48137133074), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48137133032), [release](https://github.com/desapoint/yomifold-server/actions/runs/48137133014), [parity](https://github.com/desapoint/yomifold-server/actions/runs/48137132523). The parity log verifies eight exact renames and preserved same-database restart/rescan/rename, IDs, reviewed state, preferences, progress, page bytes and checkpoint resume. All 13 applicable jobs passed; publication skipped. No later functional or structural slice included in PR #151.

### Sequential merge handoff

The owner authorized merging PRs #149, #150 and #151 in order on 2026-12-08, using merge commits rather than squashing. Main after each merge has the exact full Git tree of the qualified PR head. Before retargeting #150 and #151, the new main tree was compared to the previous tested base; both comparisons were identical. Their scopes remained six and eight zero-line renames respectively, plus existing documentation and Docker changes. Existing head checks were green; do not describe this equivalence check as a newly executed retargeted CI run.

| PR | Qualified head | Merge into main |
| --- | --- | --- |
| #149 | ca61396cc7f47707dacfe4ceeac6cae3531622b2 | 0067e52008967bfdf2536020fa3810e61ba315d4 |
| #150 | ab18e36b4f14a19b8c2c1bc52d9527e374eb9faf | 1292c884c11f8be609fb69ac2c9698f35a195f94 |
| #151 | 28088b706069546aaaece09e554749d04d7acaa2 | 3c8e537e4dd4a27ae703925d3f0df63bea3324d0 |

Subsequent structural slices branch directly from the qualified merged main and are individually qualified before merge. The fresh main push workflows at `3c8e537` are distinct from the green PR results and had not completed when this record was prepared.

## Phase 0.4 — reader and continuity relocation

Date: 2026-12-08. Plan sections 2.3.1–2.3.4, 11.6 and 12.1. Base `3c8e537e4dd4a27ae703925d3f0df63bea3324d0` on main; exact tree `1894e3f635b410331de448b9ded63eb0d05f5c6f` matches qualified Phase 0.3 PR head `28088b7`.

### Exact six-file move manifest

Paths relative to `src/MangaOrganizer.Server/`.

| Old path | New path | Original Git blob |
| --- | --- | --- |
| BookReader.cs | Reading/BookReader.cs | fad4a0f3712c338f6f0854f43a6e943e7e699fdc |
| BookReader.Continuity.cs | Reading/BookReader.Continuity.cs | c6f44ac94bf36733e54cb62bcf92314203650979 |
| LibraryStore.Reader.cs | Storage/Reading/LibraryStore.Reader.cs | 4527f0ee922fce7dde7d784a973caadc0674316d |
| LibraryStore.ReaderContinuity.cs | Storage/Reading/LibraryStore.ReaderContinuity.cs | 2c8e140b43a789d4b563240e3866746f99cc6ea4 |
| LibraryStore.ReaderContinuation.cs | Storage/Reading/LibraryStore.ReaderContinuation.cs | 85da52c68b73853d85218c2afe5e78ebfe747f8f |
| LibraryStore.YomiReading.cs | Storage/Reading/LibraryStore.YomiReading.cs | 8c3a438b67a9e05dc64baff6582284836fa4a3ee |

### Consumer and build impact

| Existing consumer / boundary | Dependency and preserved behavior |
| --- | --- |
| Program.cs | Existing singleton BookReader service registration; no DI change. |
| ReaderEndpoints.cs | Open/read page, PageRevision, progress, release choice, ending and continuity calls; preserve authorization, JSON, route and conflict semantics. |
| YomiReadingEndpoints.cs | Shared BookReader and persisted virtual chapter slices; unchanged page revision, slice identity hashing, page offsets and token validation. |
| BookReader partials | Existing ordered ArchivePage/ReaderBook contracts, manifest verification, cache limits, shared media access, VolumeChapterDetection folder parsing and chapter alignment calculations. |
| LibraryStore.Reader / ReaderContinuity | Existing source selection, page delivery, owner progress, resume, chapter alignment and virtual-slice transactions and serialization. |
| LibraryStore.ReaderContinuation | Existing release ordering, gap, next release and handoff semantics. |
| LibraryStore.YomiReading | Existing published metadata lookup and reader-token digest/storage; no authentication change. |
| Storage/PublicationStructure/LibraryStore.ChapterIdentities.cs | BookReader.PageRevision remains the alignment validity key. |
| Other reader-related files | ReaderProfiles, ReaderPreferences, ReaderDetection, ReaderProfileDetector, YomiCatalogFilters and shared media infrastructure remain in place. Endpoints stay until Phase 0.5. |
| SDK and test project links | Recursive SDK compile glob; existing provider scheduling links are unrelated. No csproj, resource, dependency lock or migration change. |
| Dockerfile / workflows | Existing recursive server COPY and src/** filters; add Reading/**/*.cs and Storage/Reading/**/*.cs to Docker context. |
| Existing tests | Foundation reader formats, on-demand pages, reader profiles/detection, exact reader alignment, folder chapters, reader continuation and Yomi API fixtures. Reuse RF01–RF09 same-database restart, virtual page bytes, checkpoint and rename suite unchanged. |

Current AGENTS and plan boundaries rechecked. Required reference documents were reviewed during preceding slices; direct consumer inspection is focused rather than exhaustive. Hosted old-path audit covers active path references and whitespace. Local clone, SDK, Docker and live-library execution remain unavailable.

### Baseline and candidate qualification

- Baseline Phase 0.3 PR: all four workflows at `28088b7` passed; exact full tree now on main. Fresh main push qualification subsequently passed: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48146434938), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48146434922), [release](https://github.com/desapoint/yomifold-server/actions/runs/48146434841), including publication.
- Candidate qualified on `eaa1c432d993f5200a89ea79dd0cb6095cd17042`: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48146984323), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48146986278), [release](https://github.com/desapoint/yomifold-server/actions/runs/48146984318) and [parity](https://github.com/desapoint/yomifold-server/actions/runs/48146984343) ([job log](https://github.com/desapoint/yomifold-server/actions/runs/48146984343/job/147763508154)) passed. Thirteen applicable jobs succeeded, publication skipped. Logs verify six exact renames and RF01/RF08/RF09 same-database, page bytes, progress, rename and checkpoint assertions. RF01–RF09 qualified at this checkpoint; subsequent final-head retry and owner-authorized merge recorded below.

### Phase 0.4 final-head retry and merge

All four workflows at `04229564a0190dc37914edc8cd1a9fed197cb968` ultimately passed: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48154696625), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48154696645), [parity](https://github.com/desapoint/yomifold-server/actions/runs/48154696628) and [development release](https://github.com/desapoint/yomifold-server/actions/runs/48154696585). The [parity log](https://github.com/desapoint/yomifold-server/actions/runs/48154696628/job/147790782184) confirms six exact moves and RF01/RF08/RF09.

The first Windows ZIP packaging smoke attempt failed at `tests/foundation_smoke.py:4394`, `assert browser.roots() == roots`, after restarting the server ([failed job](https://github.com/desapoint/yomifold-server/actions/runs/48154696585/job/147791315632)). Only documentation differed from the previously green head. The failed job was retried on the identical revision without changes or skipped assertions. The [retry](https://github.com/desapoint/yomifold-server/actions/runs/48154696585/job/147841798993) passed both Windows ZIP and installer smoke tests. Root cause remains unconfirmed; treat the failure as a recorded intermittent-risk observation, not a proven fix. Investigate recurrence independently of the source relocation.

PR #152 was merged with owner authorization into main at `effecfae132a33b5bf132e0d91b82d9010b4df72`. The full merge tree `7a3985b960f3cfc373b334fbff977abb3efab7ab` matches the qualified PR head exactly. Fresh main push CI is separate and pending at this handoff.

## Phase 0.5 — intake persistence and endpoints relocation

Date: 2026-12-08. Plan sections 2.3.1–2.3.4, 11.6 and 12.1. Base main `effecfae132a33b5bf132e0d91b82d9010b4df72`, exact validated Phase 0.4 tree. All five plan-listed files remain at their original paths. No additional layout exception is needed.

### Exact five-file move manifest

Paths relative to `src/MangaOrganizer.Server/`.

| Old path | New path | Original Git blob |
| --- | --- | --- |
| LibraryStore.ImportCoverage.cs | Storage/Intake/LibraryStore.ImportCoverage.cs | 0288bad3be67c9609111259a87a3c684097c0e2f |
| LibraryStore.IntakeNumbering.cs | Storage/Intake/LibraryStore.IntakeNumbering.cs | 1b173e8606f4eeba53f09b05ebd37e8c7f53e6a5 |
| ChapterEditionEndpoints.cs | Endpoints/ChapterEditionEndpoints.cs | 12d9051ffaf56b49a7fa02d34b9266c9dd128a8a |
| ReaderEndpoints.cs | Endpoints/ReaderEndpoints.cs | fb42fd4843077b3963c1aab99bb2babf50cadfb4 |
| YomiReadingEndpoints.cs | Endpoints/YomiReadingEndpoints.cs | 00bc32bdc7025253ffe27bb191a1df85131d2b02 |

### Consumer and build impact

| Existing consumer / boundary | Dependency and preserved behavior |
| --- | --- |
| LibraryStore.cs | DraftCoverageJoin and DraftCoverage in inventory queries; preserve staged-versus-published coverage. |
| Storage/PublicationStructure/LibraryStore.FileCoverage.cs | StageImportCoverage for unpublished coverage edits. Preserve review and revision checks. |
| LibraryStore.IntakeGrouping.cs | ReadIntakeNumbering, WriteIntakeNumbering and PublishImportDecisions; existing grouping, inferred numbering, reviewed writes and publication transaction boundaries unchanged. |
| LibraryEndpoints.cs / LibraryStore.IntakeReview.cs | IntakeNumberingEdit and existing intake plan DTOs. Keep grouping endpoints and review implementation in place. |
| Program.cs | api.MapReader and api.MapYomiReading registrations remain unchanged. |
| LibraryEndpoints.cs | MapChapterEditions and MapSeriesReaderProfiles extension registration and ReaderEndpoints.TryOwner calls unchanged. |
| ChapterEditionEndpoints | Existing chapter crosswalk, release/catalog, volume mapping, completion, preference and edition routes and authorization remain unchanged. |
| ReaderEndpoints | Existing authenticated reader routes, antiforgery, page caching/delivery, progress and continuation; same BookReader and LibraryStore calls. |
| YomiReadingEndpoints | Existing token and Yomi v1 catalog, virtual chapter IDs, page offsets and cover/page access; no Android or WebUI change. |
| SDK and test links | Recursive SDK compilation; inspected provider scheduling Compile links unrelated. Migration resources, dependency locks, schema and namespace unchanged. |
| Dockerfile / CI | Recursive server COPY and src/** filters; add only Storage/Intake/**/*.cs and Endpoints/**/*.cs to Docker allowlist. |
| Existing tests | Foundation intake grouping, reviewed numbering, split, import evidence reset, chapter crosswalk, reader, Yomi and continuation tests. Existing RF01–RF09 cross-revision parity and migration/package tests reused without changing expectations. |

The current AGENTS instructions were reread and previously reviewed required reference documents' blob IDs rechecked unchanged. The impact inventory is a focused inspection rather than exhaustive local source search; hosted RF08 covers stale paths and whitespace. No local clone, SDK, Docker or live-library runtime result claimed. The known release metadata exception from Phase 0.3 remains unchanged.

### Baseline and candidate qualification

- The exact baseline tree has passed all four Phase 0.4 PR workflows (including the successful Windows retry); fresh main push workflows were still running at implementation start.
- Candidate RF01–RF09 qualification passed; owner-authorized merge completed. Final cumulative qualification follows.

### Final Phase 0.5 qualification and Phase 0 completion (2026-12-08)

Validated PR #153 head: `0201ce17f10b9e7fc1c6bd5d6c508596e8e61bfc`; exact main base: `effecfae132a33b5bf132e0d91b82d9010b4df72`.

- [Foundation](https://github.com/desapoint/yomifold-server/actions/runs/48171619450), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48171617461), [development release](https://github.com/desapoint/yomifold-server/actions/runs/48171619335), and [cross-revision parity](https://github.com/desapoint/yomifold-server/actions/runs/48171617725) all passed: 13 applicable jobs, zero failed; PR release publication intentionally skipped. Windows ZIP and installer smoke tests passed.
- [Parity log](https://github.com/desapoint/yomifold-server/actions/runs/48171617725/job/147850786650) explicitly verifies the five exact moves, RF01/RF08 source layout checks and RF09 same-database coverage, IDs, preferences, progress, page bytes, reuse, rename and checkpoint resume. All RF01–RF09 qualified.
- Phase 0.4 post-merge main workflows also passed: [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48171169136), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48171168768), [release](https://github.com/desapoint/yomifold-server/actions/runs/48171168806).
- Owner-authorized merge of [PR #153](https://github.com/desapoint/yomifold-server/pull/153) into main: [`6ad5f7d`](https://github.com/desapoint/yomifold-server/commit/6ad5f7d36fa8f0f83a36244d9f3c0c65efa9f4e2). Verified main tree `d5f5d3bcd3729ffbb7984da3916476a0da341649` equals tested head exactly. Fresh post-merge main [foundation](https://github.com/desapoint/yomifold-server/actions/runs/48177471298), [migrations](https://github.com/desapoint/yomifold-server/actions/runs/48177471308), and [release](https://github.com/desapoint/yomifold-server/actions/runs/48177471283) were pending at handoff.

Cumulative GitHub comparison against post-#148 main `93c1b0319c804c853b7b74efd99f9be4a91ff8d2` confirms exactly 28 zero-line C# renames, no other server source changes. The previously organized `LibraryStore.ReleaseMetadata.cs` remains in its existing metadata location. All five slices were qualified and merged in order. The cumulative non-source changes consist of Docker inclusion, documentation and the cross-revision validation-only test/workflow.

The Windows root-persistence smoke assertion from Phase 0.4 remains a recorded intermittent-risk observation; its same-revision retry and subsequent Phase 0.5 packaging checks passed, but the original root cause was not established. No local .NET/Docker, actual Android device or real-library runtime qualification is claimed.

T01A structural implementation and PR qualification complete. Next: T01B catalog/count correctness in a separate functional PR from main, after checking post-merge CI and the authoritative plan. T02A follows separately. No functional implementation has started.

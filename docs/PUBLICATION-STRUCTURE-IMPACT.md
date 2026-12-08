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

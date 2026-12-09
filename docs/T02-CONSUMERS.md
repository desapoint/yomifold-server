# T02 final consumer and regression audit

Baseline: qualified #162 merge `8383ebc496b33ad49857eacc4ebc3ba27d5baa1f`. This slice is independent of the archive-component adapter in #163; no code relies on the unqualified #163 branch. Merge/qualification order remains #163, then this slice after integration with the merged tree (preserve both appended progress histories). T03 is gated on the combined result.

## Findings and corrective scope

- `Storage/PublicationStructure/LibraryStore.FileCoverage.cs`: assigned coverage used SQLite REAL plus lexical label ordering, misordering parts and named extras. Use the registered shared `chapter_sort` for chapter and volume. No label rewrite; an open coverage editor may need a refresh if its revision digest changes.
- `LibraryStore.Editions.cs`: use shared exact ordering for edition volumes and available labels, without changing reviewed membership or manifest ordinal positions.
- `Library/Metadata/Persistence/LibraryStore.Metadata.cs`: first unread chapter projection discarded parts/extras and cast labels to REAL. Select the exact label using shared order, preserve completion/association and volume-first fallback; no inferred multipart completeness or continuation gap.
- `BookNumbers.cs` cover order: use verified title context for range-start sort hints and edition-unit hints. A range start remains sorting-only, never a persisted single coverage label.
- `Storage/Intake/LibraryStore.IntakeNumbering.cs` / `LibraryStore.cs`: preserve the inferred flag through grouped suggestions. A proposed chapter 1 stays review-only and is not local evidence. Existing confirmed assignment remains authoritative. Structural extraction and suppression using newly discovered intrinsic folder evidence are T04; existing detected coverage suppresses the proposal.
- `client/src/seriesStructure.ts`, `duplicateCoverage.ts`, `EditionCoverage.tsx`: use one exact **presentation** comparer for already projected labels, no filename grammar, new identities or numeric coercion. Preserve existing numeric alias normalization and conflict review. Regression tests use decimal and ordinal/letter/hash parts.
- Remaining CAST-to-INTEGER guards in volume denominators and reported count ranges are count predicates, not identity equality. Reader numeric gap arithmetic is exact decimal and restricted to known numeric anchors; parts/extras require explicit manifest placement rather than inventing missing labels.
- Android `desapoint/yomifold-android@f30fddf451b9e11e96514b522a478c5263bf3c6f`, `app/src/main/java/eu/kanade/tachiyomi/source/yomi/YomiServerSource.kt`: chapter strings and server content IDs form catalog/manifest URLs; the Mihon Float field is legacy client presentation (non-numeric labels get sentinel), not server identity. Extension `extensions/mihon/src/main/kotlin/eu/kanade/tachiyomi/extension/all/yomiserver/YomiServer.kt` follows the same contract. No Android or extension source change. Actual mobile device qualification and new virtual chapter projection remain later tasks.
- Existing native/Docker foundation covers intake/group/coverage edit, canonical state, naming/rescan, duplicate, reader, volume and chapter catalog, scan checkpoints, reset/backup/restore and API regression. The final source inventory must be generated on CI and inspected, with exact build SHA and timing evidence.

## Qualification

Add a reproducible parser workload of 10,870 synthetic names reflecting the accepted forms, with deterministic results and bounded malformed input checks. Record elapsed time and allocation measurements; no private names or media. This is a parser-scale check, not Q01/Q02 full extraction/cache qualification at T13. Native/Docker foundation, fresh/upgrade migrations and release packages must pass. Review consumer inventory and verify combined #163 + this slice before calling T02 complete. Persisted evidence, physical boundary extraction, mapping, count and mobile cutovers remain scoped to their subsequent tasks.

Status: implementation/CI pending.

The dedicated `T02 consumer qualification` workflow inventories source consumers, publishes baseline and candidate, runs the exact-label parser workload and JS assertions, and reuses the existing indexed-library/page-byte/checkpoint parity harness. A 240-archive generated mixed-name workload records real baseline/candidate full and unchanged scan durations, bytes read, hashed/reused counts, and verifies identical indexed projections and IDs; full Q01/Q02 remain T13. The workflow uploads evidence even on failure. CI has not yet run.

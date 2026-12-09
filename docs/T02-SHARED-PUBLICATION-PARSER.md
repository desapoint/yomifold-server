# T02 — Shared typed publication parser

Scope: owner plan §3, §11.1 (P01–P27), and T02 acceptance in §13. F01–F05, especially F03/F04. T02 is not complete until the shared grammar and its consumers are qualified. Base main e28e59e2f650701162dd4da60d29092533ea6221 is the merge of T02A #156; its tree matches qualified head 1d2c131a1e39cbded07913b268e5fa3d469965d0. Latest migration is 0084; T02 does not add one.

## First functional slice

- Add typed claims and diagnostics in PublicationStructure/Models and deterministic parsing in PublicationStructure/Parsing. Retain original stem, raw tokens, raw numeric labels, exact normalized labels, UTF-16 offsets and length, source basis, scope/confidence and interval endpoints. No ID creation or page coverage assertion.
- Reuse the T02A chapter suffix classification for numeric subtitles, complete ranges and malformed expressions; do not independently expand a range in archive discovery. Exact string normalization, bounded declared integer range expansion (500), explicit decimal interval endpoints only, no guessed decimal steps.
- BookNumbers remains the compatibility facade used by scan staging, cover ordering and existing intake/coverage consumers. Single hints must not collapse explicit compound claims or ranges; a valid range start is only a sorting hint. Existing numeric-only path and nearest volume ancestor rules remain, with unresolved local volume claims not replaced by an unrelated ancestor. No new inferred chapter rows from typed evidence.
- Initial grammar is intentionally conservative: existing marked-number tokens, simple ranges and numeric subtitles; broader bracket/part/extra/edition/list and contextual bare-name/season grammar and title/grouping migration are subsequent T02 slices, not T03. Preserve existing reviewed coverage, IDs, state, paths, page order, API and historical inferred rows. Do not bump scan evidence versions yet.
- Pure parser smoke tests run in both native foundation jobs using linked production parser files, without adding packages. Reuse the existing T02A end-to-end fixture and full foundation, migration, and release gates. No real user filenames or media.

## Consumer impact ledger

| Consumer | First slice | Remaining T02 |
| --- | --- | --- |
| BookNumbers.FromPath / ExplicitChapterRange / CoverOrder | Shared typed claims projected to legacy hints and bounded range expansion | Contextual claims, safe multi-volume and alias handling, broader syntax |
| LibraryStore.cs scan staging; Storage/Scanning/LibraryStore.Hashes.cs; Scanning/LibraryFileHasher.cs | Through existing facade; cache and persisted evidence unchanged | Validate grouping and staging; versioned evidence is T03/T05 |
| PublicationStructure/Discovery/Archives/VolumeChapterDetection.cs | Same filename-range facade; folder grammar unchanged | Share contextual grammar; physical spans and broad extraction T04 |
| SeriesSuggestions; Storage/PublicationStructure/LibraryStore.FolderChapters.cs | Existing grouping and bare-number compatibility retained | Typed grouping, title/part/extra handling and false-positive regression audit |
| Storage/Intake/LibraryStore.IntakeNumbering.cs; IntakeNaming.cs; Storage/Intake/LibraryStore.ImportCoverage.cs; Storage/PublicationStructure/LibraryStore.FileCoverage.cs; chapter edition endpoints | Existing single hints, manual validation and review contract unchanged | Audit and round-trip typed coverage/naming before T02 completion |
| Reader, canonical storage, catalog, duplicate safety, mobile/WebUI | No direct schema/DTO/identity changes | Qualify existing consumers and preserve all reviewed state |

First slice fixture targets P01–P03, P06, P07, P12, P13, and bounded input in P25. Other P cases (including compound syntax/scope, edition, extras, alias and context, round trips) remain open. Test assertions are not execution results. A full rg impact matrix and platform qualification are still required; GitHub connector source inspection is not a local checkout.

No new dependencies or upstream code; repository original-code license unchanged.

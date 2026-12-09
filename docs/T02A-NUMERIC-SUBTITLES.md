# T02A — Numeric chapter subtitles

Scope: authoritative owner plan §7.0.3, E19–E23; base main `cc185ccfeda4e8b11949217ed5646fe91e100ed5` (owner-authorized merge of qualified T01B PR #155). Approved F01–F05 discovery and association, no new capabilities.

## Impact and preservation

- `PublicationStructure/Parsing/BookNumbers.cs`: distinguish a fully spaced dash followed by a numeric lexical subtitle from a numeric endpoint. Preserve the exact canonical first label (including decimals). Chapter and cover hints share classification; volume-marker behavior is unchanged.
- `PublicationStructure/Discovery/Archives/VolumeChapterDetection.cs`: consume the same chapter claim instead of its independent filename range regex. Preserve existing archive-folder evidence, range length guard (2–500), and conflict handling. Range inference still requires existing volume scope; expanding unscoped bundles belongs to later phases.
- `PublicationStructure/Parsing/SeriesSuggestions.cs`: keep the existing grouping rules; recognize em dash consistently with the other two separators in marked names. No separate title parser or persisted chapter title.
- `LibraryStore.cs` scan stage reads BookNumbers for path hints; `LibraryFileHasher.cs` invokes archive evidence discovery and may reuse evidence; file-coverage and intake numbering use existing parser/hints; CoverOrder and ArchiveCoverOrder use range-start hints. Existing persisted inferred coverage is insert-once, not overwritten on rescan. Do not rewrite prior inferred claims, reviewed assignments, progress, IDs, paths, media, or reader offsets in this slice. A later versioned evidence backfill/review is required for historical misclassifications. Full verification alone does not qualify a historical correction.
- No schema, API, Android, UI component, provider, grouping model or filesystem mutation change. Original paths retain numeric title text. Ambiguous dash+digits without a complete range or strong subtitle grammar remain unresolved under existing review behavior. General typed diagnostic evidence/title storage is deferred to T02/T03.

## Acceptance matrix (planned, not test results)

| Case | Synthetic fixture | Expected |
| --- | --- | --- |
| E19 | Volume 16 / Chapter 154 - 15-Year Lie | chapter 154, volume 16, original path, catalog count and automatic cover order |
| E20 | Ch.5 - 10 Years Later; Ch.12 - 2020 Vision; Ch.6.5 - 2 Years Later | exact first labels, no invented range |
| E21 | Ch.5-10; Ch.5 - 10; Ch.5–10; Vol.2 Ch.5-10 | explicit whole range, cover start 5, existing volume-scoped coverage |
| E22 | Ch.10-5; Ch.5-10-12; Ch.5-10 - Reunion | first two unresolved; bundle range 5–10 |
| E23 | Series 2 Ch.006.50 (2021) [group]; revision; T1.1920px; Unicode dash; bare suffix; parent volume | preserve existing hints and grouping; retain existing intake naming tests |

Tests: add generated flat CBZ images to existing foundation smoke, assert scan hints, raw paths, coverage, details and automatic cover selection on initial scan and repeated scan. Existing intake, reader, archive, identity and catalog smoke assertions remain intact. No real user media. Hosted native/Docker and release CI required; no local clone/.NET/Docker available. The full E19–E23 gate remains open until observed results; no claim of historical upgrade or Android device qualification.

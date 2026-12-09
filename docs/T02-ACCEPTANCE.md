
# T02 acceptance ledger — seventh slice

Authoritative specification: owner plan §3.1–3.3, §11.1 P01–P27, §11.7 EA01–EA17, §13 T02. Base main `8383ebc496b33ad49857eacc4ebc3ba27d5baa1f` is the qualified #162 merge. All six earlier parser/integration slices passed on #162's final head. This ledger identifies executable evidence; **candidate runtime results remain pending until exact-head CI is inspected**. The owner audit inventory is private and is not committed; all media fixtures are generated.

## P01–P27 coverage

`Parser` = linked production parser assertions in `tests/publication_parser/Program.cs` (native Windows/Linux). `Scan` = `verify_numeric_chapter_subtitles` in `tests/foundation_smoke.py`, including repeated and full rescans with content/file/series identity checks. `Naming` = `verify_intake_coverage_roundtrip`. All foundation routines execute in both native and non-root Docker jobs. Other named routines are in the same smoke file. A compatibility hint remains separate from a rich declaration; none of these tests proves arbitrary real archive boundaries.

| Case | Parser assertion / concrete regression | Integration evidence |
| --- | --- | --- |
| P01 | Raw 006.50, exact 6.5 vs 6.05, decimal order | Scan T02B Exact labels; chapter catalog |
| P02 | 0, decimal volumes, separate kind | Scan zero and volume cases; archive adapter zero |
| P03 | ch36-40 CBZ/RAR filename, five declared members, no volume | Scan T02A Unscoped range cover; EA03 wrapper/revision tests (no RAR decoding claim) |
| P04 | c001-011 (v01) exact contextual scope, raw offsets | Scan parenthetical scope; flat 239-page EA11 fixture |
| P05 | c001-008 (v01) and c007 (v02) | Scan T02C Parenthetical scope |
| P06 | Vol.02 Ch.5-10, legacy range and scope | verify_volume_chapters; flat declaration |
| P07 | Fractional endpoint interval, no interior expansion | Scan T02B Fractional interval; invalid edit tests |
| P08 | Comma/plus/ampersand compound claims, raw joins and no invented members | Scan T02C Compound list; Naming and WebUI comma-scope regression |
| P09 | Multiple volume ranges/lists incl v01-v03 and T01 à T03, sort only | Scan T02C Localized collection; collection context |
| P10 | Independent aggregate claims and null chapter scope | Scan T02B Aggregate volume; invalid qualified edit |
| P11 | Exact scoped pairs, no flattened multivolume map | Naming Multiple scopes and Legacy scopes; rename, IDs, progress |
| P12 | Invalid/reversed/chained/oversized labels, diagnostics | Scan malformed cases, invalid/stale edits; final parser load/fuzz audit follows |
| P13 | Numeric subtitle 154 / 15-Year Lie, inherited volume 16 | Scan T02A numeric titles, legacy archive folder parity |
| P14 | Context-backed bare 000, Prologue, raw spelling | Scan T02F Bare zero |
| P15 | Context-backed bare 01-04 and 5.5, exact alias | Scan T02F Bare decimal and range / Scoped bare range; Naming alias review |
| P16 | Hash, letter and ordinal parts distinct from numeric decimals | Scan T02D/T02F parts, Naming Part identity and natural cover order |
| P17 | Range plus explicit Special / SideStory, no invented label | Scan T02D Range with named extra; raw extras and naming parser |
| P18 | Absolute + season/episode alias, scoped-only no absolute | Scan T02E Season aliases |
| P19 | Volume title independent, no chapter | Scan T02E Revision and titles |
| P20 | Omnibus/Deluxe/Collector/Compilation edition unit, no original volume | Scan T02E Edition units and cover order |
| P21 | Outer volume/chapter range context only | Scan T02B/T02C/T02F collection cases |
| P22 | Verified work digits, year, resolution and ambiguous revision | Scan T02F Title 8 and resolution; series grouping tests |
| P23 | Unnumbered archive no invented chapter 1; contextual title only | Scan T02F Unnumbered collection; structured collection plus Ch.2 in verify_archive_chapter_folders; reviewed numbering preview |
| P24 | Explicit title, year/status/language/group raw annotation separate | Scan T02E Revision and titles; EA05/EA07 |
| P25 | Unicode markers/dashes/raw offsets, input length, invalid UTF-16, consistent numeric-part API bounds | Scan and bulk coverage validation; final seeded fuzz/load audit follows |
| P26 | Exact declared/edited coverage round-trip and safe fallback | Naming same-volume, multiple scopes, parts/extras, inferred range, legacy scopes, reviewed state and metadata after rename |
| P27 | Exact decimal/part/extra order, canonical spelling and ordinal sort | verify_chapter_crosswalk edition manifest; verify_bulk_file_coverage; Naming and cover order |

## EA applicability

The EA cases span multiple later phases. Qualify the portions whose inputs and outputs are parser/compatibility evidence in T02; leave actual structure extraction, persisted spans, canonical reconciliation and mobile cutover to the tasks specified by the plan. This is not a waiver of the remaining EA assertions.

| EA | T02 executable evidence | Separate planned gate |
| --- | --- | --- |
| EA01 | Raw suffix A/a/b, title, unclassified group tag offsets, exact base and case normalization | T04/T06 asset equivalence and physical spans |
| EA02 | Wrapper volume claim, C14.0 -> 14, C14.5 title, no wrapper chapter | T04 unassigned cover and child spans |
| EA03 | ch36-40 declared members, prefixed C37v2 separate revision, no volume | T04 generated 27/28/37/19/27 groups and qualified CBZ/RAR decoder |
| EA04 | Ch.013.5, numeric folders 15–19 only with explicit caller corroboration; otherwise no label | T04 sibling-based corroboration and negative physical partition tests |
| EA05 | Chapter 0, Prologue, language and raw group tag; pure tags yield null title | T04 verified page spans/group provenance |
| EA06 | Outer v09 and inner v08/ch31 separate claims; existing conflict whole-file fallback | T04/T06 retain individual spans/conflict and reviewed scope |
| EA07 | 8 and 8.5 with independent subtitle Part 1/2 observation; 11.2 and 12.5 exact order | T06 reviewed publication-unit reconciliation |
| EA08 | No-dash Step 1/2, localized/Unicode subtitle | T04 extracted title observations, T06/T07 preferred title |
| EA09 | Leading ordinal 11, volume 2, chapter 10, title independently retained | T04 physical/logical order and wrapper traversal |
| EA10 | Category Ch. Extra/#/numeric wrapper not chapter; explicit 1.5/3.5 leaves; unnumbered structured collection not chapter 1 | T04 partial/unassigned physical entries |
| EA11 | Flat 239 generated pages declared 1–11, full-file fallback; title-only archive not chapter 1 | T04 validated actual boundaries or declared-only state |
| EA12 | 166.5 matching filename label/title; no parser remapping arithmetic | T03/T06 complete XML mismatch batch review and stable IDs |
| EA13 | Counts not a label; no new metadata parser in T02 | T04 ComicInfo extraction/roles/DTD limits, T06 reconciliation |
| EA14 | Logical exact decimal and ordinal sort; existing reader page order unchanged by adapter | T04/T08 manifest order/offset versioning |
| EA15 | Raw component offsets, bounded path adapter; no extraction | T04/T13 safe manifest/path/duplicate-entry tests |
| EA16 | Invalid/unresolved parser diagnostics and bounded input | T04/T05 partial/failed extraction status and retry |
| EA17 | Existing loose folder eligibility and physical page readers preserved in foundation | T04/T06 complete loose-structure and asset equivalence |

## Reproducibility and safety

Run `dotnet run --project tests/publication_parser --configuration Release` and `python tests/foundation_smoke.py --app publish/MangaOrganizer.Server[.exe]`; Docker uses the same Python suite with `--image`. Foundation already runs both parser/coverage client assertions and all legacy reader/manifest regressions. The adapter keeps existing conservative physical eligibility: single marked numeric chapter, optional preceding explicit volume, existing spaced subtitle; compound, bare, season, part, tag-only and ambiguous folder interpretations do not enable new slices. Source evidence is retained in typed values; T03 persists it and T04 validates structural candidates. The legacy path reader uses a bounded per-read component cache, not a second grammar. No schema, DTO, media, page order or scan stamp change. Final exact-head results and any failures belong in progress.md. Consumer/regression/performance audit remains the next separate slice.

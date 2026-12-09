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

## First-slice implementation checkpoint

[Draft PR #157](https://github.com/desapoint/yomifold-server/pull/157). Production and tests at `d68d85ffe0c0f4f713b5b022cfd8ac0452c071d7` (initial implementation `14714aa`). See [progress.md](../progress.md) for baseline evidence, validation and remaining tasks.

- `Models/PublicationNumber.cs`: normalized numeric value, shared numeric sort key, claim/interval/provenance/diagnostic contracts. Decimal equality does not use binary floating point or integer truncation. Raw labels are independent of normalized value equality.
- `Parsing/ReleaseNameParser.cs`: bounded 4096-character component parser, 100 ms regex timeout, maximum 500 declared integer members; path compatibility bounded at 32768 characters. Existing marked-number boundary, exact raw text/UTF-16 positions, existing numeric-subtitle distinction, safe rejection of reversed/chained/oversized/unsupported compound expressions. Scope namespace is unknown for chapters and edition for volumes; full qualified membership/alias grammar is not implemented yet. Numeric subtitle candidate is raw suffix text (tag classification is later).
- `Parsing/BookNumbers.cs`: delegates legacy hints, filename range expansion, numeric normalization and exact numeric sort key. Legacy reviewed manual range/part grammar and cover selection logic remain in place. No independent filename range classifier remains.
- `tests/publication_parser/`: linked production parser smoke assertions. `foundation.yml` invokes the project in both native jobs. Existing `verify_numeric_chapter_subtitles` integrated smoke adds four synthetic cases for exact decimals, fractional interval, collection ancestor and aggregate volume. No test removals. All new runtime results pending.
- Neither full T02 nor any later phase is complete; scope and blockers are tracked in progress.md.

## Second slice — compound numbering and explicit volume scopes

Base `b055b9e9b8562af2f3450c34a094b92425147436` is the owner-authorized merge of PR #157, matching its exact qualified source tree. Plan §3.2, P04–P12 and E19–E23. No new dependency, migration, API contract or persistent evidence version.

- Extend the existing lexer and suffix classifier, not a second parser: same-kind repeated/bare list members, explicit comma/plus/ampersand joins, repeated marker endpoints and localized ranges; preserve raw member text, joins, exact labels and bounds.
- A chapter claim may reference the offset of its explicit single volume claim. One valid volume applies to one coherent numbering expression; multiple volumes require separate explicitly joined volume-first groups. Aggregate volume intervals/lists do not imply chapter-to-volume membership. Bound total declared members to 500 per namespace; invalid/unsupported members cannot become a truncated valid legacy hint.
- Enclosed exact tokens can supply volume scope. A compact padded parenthesized v-label immediately following a chapter expression is a volume candidate (e.g. c001-011 (v01)); an unpadded short v-tag or conflicting contextual tag is retained as ambiguous revision/volume evidence rather than a volume assignment. Arbitrary text inside release tags is not a numbering expression.
- Compatibility projections remain conservative: safe unique single hints and simple range sorting/filename expansion; compound and multi-volume evidence cannot be flattened into a legacy single chapter or coverage map. No historical inferred-coverage rewrite. Preserve existing scanner hash/checkpoint format; structured compound publication and durable evidence follow later phases.
- Narrow grouping guard: do not let a recognized bundle or unresolved numbered expression fall through to bare-chapter inference or guessed first-chapter staging. Use the typed result to recognize complete terminal compound numbering expressions for grouping; preserve ordinary known-title/creator heuristics.
- Extend existing linked parser smoke and full-server fixtures; retain all prior tests. P11 full naming/coverage-edit roundtrip, part/extra/season semantics, complete title/grouping and broader consumer audit remain open. This is a separately reviewable slice of T02, not the T02 completion gate.

## Third slice — chapter parts, named extras and ordering

Stacked on qualified compound-scope slice PR #158; this branch targets `feat/t02-compound-numbering-scopes` and is not independently mergeable until that base is merged. Plan §3.2 and P16/P17/P27; E23 regression preservation.

- Numeric chapter identity remains exact base decimal plus a separate part identity. Support letter suffixes (`7a`, `7b`), ordinal parts (`7 Part 2`, `7 Part 10`) and marked hash ordinals (`Ch.020#1`) without converting a part to a decimal or discarding the raw suffix.
- Recognize explicit named-extra labels (`Special`, `SideStory`, `Extra: Afterword` and the Windows-safe filename spelling `Extra - Afterword`, `Prologue`, `Epilogue`, `Bonus`, `Omake`, `Oneshot`, `Interlude`, `Afterword`) only as a complete standalone label or an explicit compound-list member. A word appearing as arbitrary title prose is not an extra.
- Retain extras as typed claims, with raw text, kind and stable display label; don't fabricate a numeric chapter. Allow an extra after a numeric filename range without suppressing that range's existing integer coverage projection.
- Extend shared natural ordering so decimal base labels compare exactly, letter parts compare consistently, ordinal parts sort numerically (part 2 before part 10), hash ordinals sort numerically and named extras have deterministic stable fallback order. Preserve legacy numeric and named-label ordering where already established. Canonicalize recognized part and extra labels consistently for parsed and manually projected coverage, while keeping raw source spellings in typed observations.
- Project only a single unambiguous part/extra to the legacy chapter label; compound lists remain unflattened. Use the same shared suffix grammar for series-title removal/grouping and archive/cover sorting. No schema, API or naming-template roundtrip changes in this slice.
- Test positive/negative parsing, exact raw offsets, numeric base vs part identity, canonical spelling, natural order, standalone extras, `v01 c01-08 + Special`, `v39 c383-389 + SideStory`, title-prefix extraction, and preservation of existing integer range coverage. Add focused cases to native parser smoke and synthetic full-server fixtures. No real user media.

Not covered yet: unmarked `020#1` extraction in a real release filename (requires verified-title/sibling context), P11/P26 naming and coverage edit round trips, edition/revision and season/episode aliases, broader title context, complete P01–P27/EA audit, persisted evidence and physical spans.

## Fourth slice — edition context, revision annotations and season/episode aliases

Base main `5cfd4cdf90d49a63cac39de59ad4d2644b1f350a`, after qualified PRs #158/#159. Plan §3.2, P18–P20, P22/P24 and archive example A03. Preserve prior E19–E23 coverage.

- Recognize an explicitly joined Season N / Ep. M (including bracketed season) as a typed, season-scoped alias with raw offsets and exact labels. Link to the one preceding, explicitly marked single chapter only when a direct subtitle separator or whitespace joins them. That chapter observation is absolute in this explicit paired syntax. Do not project a season-local episode to the legacy absolute chapter field, perform offset arithmetic, or treat a season as a volume. Ordinary unscoped episode markers keep their legacy behavior. Conflicting/multiple aliases remain separate and unlinked.
- Recognize exact adjacent chapter revision suffixes such as C37v2 (not a part, decimal, new chapter, or volume), retaining revision text/label separately. Preserve existing ambiguous short bracketed/parenthesized v-tags and contextual padded volume behavior. Classify exact terminal annotations (Fixed, End, year, Digital, known language, resolution, unclassified tag) without treating status as verified finality or unclassified text as verified group provenance.
- Explicit edition markers (Omnibus, Deluxe, Collector's Edition, Compilation) in exact trailing tags and directly numbered edition-unit expressions distinguish edition units from ordinary volume claims. A v01 claim in an explicitly omnibus-marked release is edition unit 1; retain the raw claim but do not project it as original-volume membership or apply its label to all chapters. Ancestor edition-unit context cannot manufacture volume membership. No inferred omnibus-to-original-volume ratio.
- Include the real audit spellings `Collector's Edition v01` and `(Digital-Compilation)` as edition context. A single edition unit supplies a separate cover-order key, never original volume coverage. Preserve meaningful edition-specific work-prefix wording; an edition tag by itself is not a work title.
- Retain explicit spaced-dash chapter/volume subtitles, including the subtitle after a linked season alias, stripping only terminal annotation runs; preserve raw stem, punctuation and Unicode. Do not apply a bundle title to each chapter. Keep broad contextual title recognition/bare suffixes for the next slice.
- Extend typed grouping guard for edition/season/revision expressions and use complete recognized suffixes to recover work prefixes. No schema, persisted-evidence, media, mapping, API or Android changes. No naming/coverage-edit round-trip changes here.
- Test P18/P19/P20/P22/P24 and A03 revision parsing, alias nonprojection, conflicts, offsets, tags, scoped-only and omnibus ancestor guards, exact subtitles and existing numeric/compound compatibility; extend synthetic full-server scan/coverage/rescan tests without real media. Qualify hosted Windows/Linux/Docker foundation, migrations and release before requesting merge.


## Fifth slice — contextual title extraction and bare numbering

Base main `c218c2ae316ba8d8b4915c5409b3076a7c4613b7`, exact qualified #160 tree. Owner plan §3.2 and P13–P16, P21–P25; parser-level EA01/EA05/EA08/EA09/EA11.

- Treat a verified title prefix or a corroborated series folder as context; interpret subsequent unmarked numeric tokens with the existing typed number/range/part lexer. Sibling candidates remain provisional until corroborated, never create a chapter solely by removing the final number of an otherwise unverified title.
- Preserve work title digits, exact chapter decimals, zero, raw part labels, and declared intervals; retain explicit marker precedence and independent ancestor volume/collection scope. Support lexical chapter subtitles without mandatory dash and preserve narrative punctuation, not release annotations.
- Stop scan-time automatic first-chapter assignment for unnumbered releases; explicit reviewed corrections and review-only suggestions remain distinct. Update existing tests to assert absence of invented coverage and add positive/negative contextual cases. No data migration, API change, media writes or persisted evidence version change.
- Intake naming/coverage round trips, full P01–P27 and applicable EA qualification, consumer/regression/performance audit remain the next three T02 slices. Archive discovery and persisted evidence remain later phases. Do not claim T02 complete.


## Sixth slice — intake naming and coverage round-trip

Base main `21541bd69612c0628e963164ff93f2ba6c81cab0`, qualified #161 merge. Plan §3.3 and P11/P26/P27. Keep explicit interval declarations, reviewed membership and page evidence separate.

- Route exact reviewed numeric range/list and qualified scope expressions through the existing typed lexer; preserve legacy named labels and numeric `volume:chapter` edit form. Bound expansion; reject reversed, oversized, fractional-interval and incomplete expressions instead of guessing membership.
- Render naming from actual reviewed chapter–volume pairs, with inferred same-volume members when no review overrides them, not merely the compatibility single chapter hint. Preserve parts and named extras using path-safe grammar, and preserve qualified scope groups rather than independent aggregate volume and chapter lists.
- For complex membership, verify generated names against the shared parser; do not offer a misleading rename when a template, unsafe title or length limit cannot encode the exact pairs. Existing reviewed decisions remain in their current tables and travel with content identity. Complex filename declarations may supply review-only coverage suggestions; no new automatic chapter identities or physical page ranges.
- Test exact typed round trips, same-volume bundles, qualified multiple volumes, named extras, stale/invalid edits, legacy templates, review/rename/rescan, and inventory previews. Subsequent full acceptance and consumer/performance qualification remain separate; no persisted evidence schema change.


## Seventh slice — P01–P27 and applicable EA qualification

Base `8383ebc496b33ad49857eacc4ebc3ba27d5baa1f` (qualified #162 merge). Recheck all prior assertions and explicitly cover archive-folder parser observations. Reuse the shared parser for the legacy archive-folder reader adapter, without widening physical slice eligibility or changing archive ordering. Separate title-level part observations from chapter identity; keep raw offsets and unverified group annotations. A pure numeric archive directory is not a chapter without caller-corroborated sibling structure. Preserve outer and inner evidence independently; no new conflict resolver, persisted spans or chapter registry in T02. See the dedicated acceptance ledger and native parser suite. Full consumer/performance audit follows as a separate qualified stack entry.

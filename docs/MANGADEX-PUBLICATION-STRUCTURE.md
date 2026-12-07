# Future MangaDex publication-structure provider

Status: design reference only. No active chapter-feed adapter, API endpoint, cache, matching algorithm or provider-map storage should remain. MangaDex remains a series metadata provider via the existing remote metadata interface. Do not restore the old code as the implementation of a new provider.

## API and identity

- API documentation: https://api.mangadex.org/docs/ .
- Identify a series by its linked MangaDex manga UUID. Existing title search and listing endpoints are series-level operations and remain supported.
- MangaDex's manga feed endpoint exposes chapter **releases**, not an official complete publication catalogue: GET /manga/{manga UUID}/feed.
- Useful query parameters: limit, offset, order[volume], order[chapter], translatedLanguage[], includes[]=scanlation_group. The retired integration used 50-item reference pages and 500-item compact pages. Validate current API limits and semantics before implementation.
- The feed response exposes data, total, limit and offset. Each chapter resource has its own UUID and attributes.volume, attributes.chapter, attributes.title, attributes.translatedLanguage and attributes.pages; related scanlation groups may identify release provenance.
- GET /manga/{manga UUID}/aggregate is worth evaluating for unique listed chapter labels and language/group filters; it is still release-derived.
- GET /cover with manga[] can provide volume cover evidence, including volumes lacking listed chapter releases. A cover does not establish chapter membership or edition page counts.
- Series-level lastChapter and lastVolume fields are publication hints, not verified totals. A final chapter label is not a count.
- Reuse shared HTTP authentication, rate limiting, backoff and request safety. Personal-client OAuth support is already implemented for series metadata; do not retain a second authentication mechanism.

## Failure modes in the retired implementation

The old provider accepted only numeric chapter and volume pairs, discarded conflicting volume assignments, used all translation languages together, and capped enumeration at 10,000 release entries. It grouped release page counts and compared their sums with complete local archives. Missing scanlations, multiple editions, unnumbered specials, repeated release entries, partial pages, front matter and double-page splits made those comparisons unreliable. Its confirmation flow also coupled provider publication metadata to file coverage and chapter equivalences.

## Requirements for a fresh implementation

1. Introduce a separate publication-structure provider contract only when a real provider is implemented. Keep it independent of series search and metadata refresh.
2. Separate series identity, canonical chapter identity, edition and volume membership, release metadata, and actual file coverage. Support multiple providers simultaneously and retain provenance and conflicting claims.
3. Preserve original explicit labels, including chapter zero, decimal labels, named extras and edition-specific numbering. Count identities independently from their labels. Never synthesize chapter labels from a reported chapter count.
4. Distinguish unknown, partial, conflicting and complete listings; never treat missing upload records as missing publications.
5. Store release-specific page counts and edition-specific published page counts separately. Do not add counts from unrelated releases to infer a volume's physical page boundaries.
6. Match actual local pages using embedded navigation, local image fingerprints, or reviewed boundaries. Treat estimates as uncertain.
7. Review and confirm publication structure independently of file associations, edition links and physical page mapping. Provider updates must not silently overwrite reviewed assignments or reading state.
8. Benchmark real series with missing releases, multiple languages, decimal chapters, extras, alternate editions and conflicting volume numbers; test pagination, rate limits, disabled providers, missing metadata, stale data, and offline behavior.

## Retirement and migration

Migration 0081 removes the provider-map table and view and restores provider-independent chapter-label evidence. Historical migrations are immutable. Preserve explicit file coverage, manually reviewed links, edition manifests and durable chapter reading identities; previously inferred remote volume links may disappear. Existing series-level MangaDex links remain valid.

For historical investigation only, the pre-retirement source can be inspected in Git history at commit f91117fe4d827b3c3947b5476d22f2876c12833f. Start a new implementation from the provider contract and verified API behavior rather than copying the retired implementation.

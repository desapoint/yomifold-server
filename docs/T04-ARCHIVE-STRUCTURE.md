# T04 archive structure extraction

Base: the T03 merge at `3c59be2`. The extractor returns intrinsic evidence for one content version. T05 schedules and persists extraction against current indexed content. T06 will combine it with independently reviewed edition and sibling evidence. An offset describes a physical position in this archive. It does not establish a canonical chapter, completeness of an edition, or a safe progress update. [Scan-time extraction](T05-SCAN-ARCHIVE-EVIDENCE.md)

## Contract

- Use the same ordered, readable page manifest as the reader, with its existing cover promotion, page filters, and revision. Report zero-based inclusive positions. Keep physical order and logical numbering separate.
- Preserve typed folder observations through wrappers, including raw labels, titles, volume declarations, ranges, parts, and revisions. Resolve a span only for a contiguous, explicitly labeled folder or repeated chapter-specific page names. Keep uncovered pages and competing claims. A bare numbered folder is structural evidence until independently corroborated. Ranges, page counts, gaps, and guesses never create per-chapter offsets.
- Treat ComicInfo counts, numbering, page types, and bookmarks as declarations. Bound XML and resolve valid image references from the reader's candidate entry list to actual reader positions. Keep malformed, missing, and ambiguous declarations distinct.
- Use existing decoder and filesystem limits, reject unsafe or duplicate page identities, and bound evidence and repeated decompression. Retain partial evidence when possible. Use the existing manifest path for loose images. PDF and EPUB navigation, nested archives, image matching, and OCR require separate qualification.
- Keep the existing scan coverage and reader slicing decisions during T04. No schema change or automatic chapter renumbering is required. The existing T03 payload supports an optional extraction detail record.

## Qualification

Use synthetic archives to exercise chapter wrappers, parts, decimals, title and revision evidence, reordered and unassigned pages, conflicting volume scopes, bare and flat layouts, and malformed or ambiguous archive and XML input. Verify an actual RAR decode as well as CBZ/ZIP and the existing loose image reader. Verify persistence compatibility and run the existing reader regression suite.

The 139-page fixture contains a cover and five chapters of 27, 28, 37, 19 and 27 pages. It uses reversed physical entry insertion to verify natural reader ordering. The same assertions run against CBZ and stored RAR4/RAR5, with and without the solid flag. Additional fixtures exercise the actual loose-image reader and persist/re-read evidence for the SHA-256 of a generated archive. The fixture suite covers manifest eligibility and indices. Full image decoding, compressed production samples and Android behavior are outside this evidence.

```sh
python tests/t04_archive_fixtures.py /tmp/t04-archives
dotnet run --project tests/publication_evidence --configuration Release -- /tmp/t04-archives
```

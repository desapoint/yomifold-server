# T08 reader manifest and offset versions

- Bind saved chapter alignments to the content IDs and the ordered readable manifests of both releases. Bind mobile chapter slices to the parent release and its ordered manifest. The manifest fingerprint includes the page-order revision and the identities of readable pages in their physical order. Build it from the reader's existing manifest, including cover promotion.
- Validate a stored range before using it. A missing or mismatched fingerprint, changed page-order revision, or out-of-bounds range cannot supply a reading offset. Web reading falls back to the file's own position when it has no currently verified chapter boundary. A known mobile slice with stale evidence can still open its full parent when that content is readable in the requested library. A fresh catalog lists the full file until its chapters can be verified. When a scan indexes a replacement as new content, the catalog opens that replacement by its own ID.
- Keep physical page order, per-file reading progress and completion, and the existing virtual chapter ID scheme. Previously saved offsets without a fingerprint need fresh verification. Re-verifying an unchanged slice keeps its ID. Requests for virtual chapter pages revalidate their cache because the slice can fall back to the full file.
- Save the manifest with subsequent position updates. Older positions remain usable in their own files. A cross-file resume needs both verified manifests and a position recorded against the source manifest. The Web reader sends the source manifest for explicit release switches and the active manifest for position updates.

## Verification

`python tests/t08_reader_offsets.py --app <published executable>` uses CBZ fixtures to check a migration with saved progress, invalidation without a changed page count, the Web and mobile full-file fallback, page delivery and cache revalidation, and reuse after boundaries are verified again.

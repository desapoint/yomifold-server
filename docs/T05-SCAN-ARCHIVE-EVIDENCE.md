# T05 scan-time archive evidence

Library and Import share the existing scan. Hashing inspects an archive only if its verified SHA-256 lacks evidence for the current extractor and reader page revisions. Identical bytes in one scan or across roots reuse the same intrinsic result. Full scans still verify file bytes. Renames preserve intrinsic observations while publishing a new, root-qualified location snapshot.

Stage observations in the scan's temporary tables. Read ordinary archives from the same verified handle used by hashing. Before publishing, revalidate the staged sources with their file identity and change time. Where those observations are unavailable, verify the digest again. Loose images use the existing ordered image-set digest. If a verified source changes, retry once with fresh discovery. A second change leaves the previous published inventory available and the scan incomplete. Pause and stop use the existing checkpoint; unpublished extraction is discarded and resumed work checks the durable cache again.

Copy file lookup inputs and reusable extraction keys to temporary tables before hashing. Look up extraction keys in bounded catalog batches so hashing and archive inspection hold no catalog read transaction. If concurrent maintenance removes evidence that the scan reused, retry before publishing.

Publish snapshots and cache entries in the inventory transaction, after current review/grouping state has been applied. Reuse T03's root-qualified folder context, path history and content/extractor/page revision key. Keep unchanged snapshots and cache records, including timestamps. Directory context preserves discovered ancestry and does not assert chapter completeness. Whole-file and chapter reading continue to use the existing catalog and reader projections. T06 will consume the observations when preparing reviewed mappings.

## Verification

`python tests/t05_scan_evidence.py --app <published executable>` tests Library and Import roots, shared cache entries, revision invalidation, loose images, malformed archives, and a rename that retains history. It replaces an archive with a same-size file at the same modified time after hashing and verifies that the abandoned hash never reaches the catalog or extraction cache. The native foundation workflow runs this fixture on Linux and Windows.

The cross-version fixture upgrades the merged T02 database from schema 84 to 88, checks page bytes, chapter IDs, reading progress, and preferences, and resumes a paused scan. In the local 240-archive fixture, the unchanged scan took 0.43 seconds on T02 and 0.56 seconds with T05. The filesystem did not support quick-scan hash reuse in that run. Both runs hashed 240 files and read 46,210 bytes in the hashing phase.

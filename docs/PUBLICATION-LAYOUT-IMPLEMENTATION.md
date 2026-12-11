# Publication layout implementation

The [December 11 specification](plans/plan-2026-12-11.md) preserves the historical audit and the expanded acceptance matrix. This tracker reflects the implementation after the spec's original baseline.

## Baseline

- Server `main` at `aefd9e5cfc457b27bd4f6c42cc1fb9c3b780cefe` includes PR #180 and migrations through `0094-cover-etags`. Its [server release run](https://github.com/desapoint/yomifold-server/actions/runs/48811269950) passed. The current branch builds on this code.
- Phase 0 and T01–T08 landed in the series of PRs linked in the [roadmap](ROADMAP.md#publication-structure-refactor-separate-implementation-sequence). T08 covers existing file-bound offsets and progress. The expanded T08 gate also requires the ordered sequence resolver from T17. Web chapter entry and manually mapped chapter starting pages landed in PRs #175 and #178.

## Existing state to reuse

| Area | Existing source of truth | Expanded work |
| --- | --- | --- |
| Work and canonical chapter | `catalog_work`, `canonical_chapter`, crosswalk, publication declarations and title review | Keep existing IDs and reviewed aliases. Represent release-local chapter identity and correspondence separately. |
| Versions in Tools | `release_tag`, `LibraryStore.Versions`, `/api/versions`, release tag evidence and bulk editor | Versions groups and edits attributes of existing files. Carry these attributes and APIs forward. A tag value alone cannot establish a layout or canonical equivalence. |
| Edition, volume and local releases | `edition_volume_manifest`, `edition_volume_release`, `content_chapter`, `ChapterEditionEndpoints` | Reuse reviewed edition membership and file associations to form Default. Keep independent layouts editable without changing canonical numbering. |
| Scan and physical pages | `library_content` digest, file/root associations, `structure_archive_extraction`, `BookReader` | Persist the physical ordered manifest independently of release layouts. Verify published source access at the reader boundary. |
| Reader, progress and preferences | `reader_chapter_alignment`, `reader_chapter_starts`, `reading_progress`, `preferred_chapter_release`, `BookReader.Continuity` | Reuse manifest-bound offsets and existing positions. Add release-specific logical positions and verified correspondence before enabling cross-release continuity for new layouts. |
| Mobile | `yomi_chapter_slice`, `YomiReadingEndpoints`, Yomifold built-in source, Mihon extension | Preserve opaque IDs and existing physical page URLs. Extend catalog and page resolution to multiple assets and qualify unchanged clients plus any client changes in their normal readers. |
| Import and deletion | `import_release_draft`, catalog confirmation, file operations and `managed_trash_entry` | Add per-file release destinations and transactionally protect files used by another live release before admitting them to trash. |

## Reader performance slice

Migration `0095-reader-page-manifests` stores immutable physical page maps by content and reader page revision. Scans reuse the page order they already compute and publish it with the verified inventory. Older files without a valid map are indexed on first verified read. The first Mihon catalog request can also build a missing map for a volume eligible for chapter slicing. The catalog uses the same verified chapter ranges and identifiers before and after upgrade. Archive identity and published-root access are checked when opening or serving pages.

The Web reader starts at its verified chapter entry or saved position and defers optional cross-release alignment until the first visible images load. A deferred alignment updates chapter indicators without moving the reader. Explicit edition switches retain their verified position transfer. Browser and mobile readers retain their existing full-file fallback when legacy offsets are stale.

## Release layout slice

Migration `0096-publication-release-layouts` ties a layout to the existing stable work ID. File release tags and canonical chapter associations remain in their existing stores. The work ID also identifies the implicit Default layout. Until an owner saves an explicit layout, existing catalog and reader projections remain available with their original IDs.

An explicit save records an immutable snapshot and a revision, then updates the indexed sequence and active source references in the same SQLite transaction. A Save spanning several edited releases either publishes the entire batch or leaves every revision as it was. Normal pages and Extras have independent sequences. A chapter may use noncontiguous pages from several published assets in the selected series. Each page remains bound to its own archive manifest. Sequence URLs require the active revision and current access to the source. Managed deletion and duplicate quarantine exclude files used by saved layouts. Save rechecks source availability and blocks an active deletion or quarantine. A custom layout can be retired without touching its source files or earlier snapshots.

The Library chapter and volume map exposes layout editing under **Editions → Manage release layouts**. It supports independent layout and structure copies, ordered page assignments, Extras, per-release drafts, explicit saves, session undo/redo and loading earlier revisions into a draft. Auto-map previews already-proved chapter ranges from the same reader evidence and leaves unmatched pages in the source. It reports competing assignments and edits only the draft. File and edition coverage editors remain available. The visible Tools label and canonical URL use Releases, and legacy Versions URLs still resolve.

## Mihon export slice

A series can opt into exporting one saved release layout to token-authenticated Mihon clients. Export order and numbering are separate from Web and Yomifold Android preferences. A chapter's opaque ID stays stable while its layout revision changes. Stale page URLs are rejected and the refreshed chapter manifest supplies the current revision. Normal pages outside chapters are available in a separate reading entry. The extension's existing wire format carries the sequence without an APK change.

Local API smoke covers legacy catalog parity, cookie-versus-token scope, exact cross-archive bytes, supplementary pages, stale revisions, stable IDs and switching back to the existing catalog. Stock Mihon sort behavior and actual device reading and downloads still need qualification.

## Remaining gates

- [ ] **PR #181 merge blocker** — An explicit chapter link can open the wrong page when its first cross-release alignment is deferred. Keep chapter selection on the initial request when alignment is needed and test the first open of a flat volume with standalone chapter copies.
- [ ] T09: finish virtual-entry lifecycle and compatibility across all native readers. Legacy slices and Mihon layout entries already have separate resolution and regression coverage.
- [ ] T16–T17: project existing verified associations into the editable Default, finish source metadata consolidation and canonical chapter-portion correspondence. The explicit layout and ordered page storage are in place.
- [ ] T11, T18 and T22: full source trees, search and reciprocal locate, Auto-map conflict confirmation and scan/import integration, cross-release Move and correspondence review. The first editor handles manual assignments and explicit revision saves.
- [ ] T19–T20: release-scoped Import and scan assignment, release-and-eligible-files deletion preview and integration. Existing managed deletion protects sources used by explicit layouts.
- [ ] T10 and T21: native Web and Android release preferences, verified fallback and continuation, and Mihon/Android device qualification. Per-series Mihon export is available through the server API and layout editor.
- [ ] T12–T15: duplicate and reset integration, authorization and performance measurements, upgrade validation, documentation and audit export.

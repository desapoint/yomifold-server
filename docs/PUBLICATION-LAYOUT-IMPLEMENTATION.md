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

Migration `0095-reader-page-manifests` stores immutable physical page maps by content and reader page revision. Scans reuse the page order they already compute and publish it with the verified inventory. Older files without a valid map are indexed on first verified read. A catalog with existing Mihon virtual links can rebuild only their missing maps, preserving those chapter IDs through upgrade. New slices still require proved page ranges. Archive identity and published-root access are checked when opening or serving pages.

The Web reader starts at its verified chapter entry or saved position and defers optional cross-release alignment until the first visible images load. A deferred alignment updates chapter indicators without moving the reader. Explicit edition switches retain their verified position transfer. Browser and mobile readers retain their existing full-file fallback when legacy offsets are stale.

## Remaining gates

- [ ] T09: persisted, revisioned reading entries from stable layouts and verified legacy slice compatibility.
- [ ] T16–T17: compatibility consolidation, editable Default and independent layouts, stable logical page occurrences, Extras, correspondence and ordered multi-asset reading.
- [ ] T11, T18 and T22: durable draft revisions, mapping editor, release management and correspondence review.
- [ ] T19–T20: scoped import assignment and shared-page deletion protection.
- [ ] T10 and T21: release-aware Web and Android reading, Mihon export and device qualification.
- [ ] T12–T15: duplicate and reset integration, authorization and performance measurements, upgrade validation, documentation and audit export.

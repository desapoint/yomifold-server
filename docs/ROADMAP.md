# Roadmap and acceptance gates

The table orders the approved scope and records the remaining acceptance gates.

| Phase | Work | Exit gate |
| --- | --- | --- |
| 0 | Complete source/runtime audit and record the approved initial scope, stack and license | Evidence and acceptance criteria for each initial feature. [Completion ledger](source-audit/COMPLETION-LEDGER.md) |
| 1 | Shared API/UI, auth, config, DB, Windows/Docker smoke builds | Same fixture on both, restart persists |
| 2A | Responsive catalog and folder picker, then series grouping, cover previews, content hashes and chapter associations | Group and review folder and title candidates. Relink moved files by verified hash. Distinguish exact copies, physical aliases and different releases of the same chapter. Preserve original files. [Catalog identity and association](CATALOG-ASSOCIATION.md) |
| 2B | Start with CBZ and image ZIP in the shared WebUI, then expand formats in the approved order | Verify right-to-left paging, vertical scrolling and progress handoff across Android, Windows and Linux. [Reader formats and acceptance](REMOTE-READING.md#reader-formats) |
| 2C | Required physical file organization, duplicate resolution and intake moves after verified or manual association | Verify backup and restore before enabling managed changes. Verify no-overwrite, revalidation and recovery across conflicts, mount loss and interrupted operations. Unmatched files remain eligible to read. [Import intake and association](FILE-ORGANIZATION.md#import-intake-and-association) |
| 3 | Required separately managed Suwayomi companion, manual authorized downloads, persistent queue and reviewed import | Exercise a synthetic extension on Windows and Unraid. Verify retries and repeat requests create one verified import with provenance. |
| 4 | Optional device uploads and server subscriptions | Upload retries create one verified import. Subscribed libraries retain separate identity and credential contexts. |
| 5 | Target qualification for the installer, portable builds, Docker and Unraid template | Actual installs, nonroot operation, backup and rollback, and release qualification on the selected targets. |

Tests: corrupt archive, traversal, oversized images, decimals/splits, language editions, related title collisions; no rename overwrite; missing mount/locked file/full disk and restart recovery; copy/hardlink on actual target filesystem; auth bootstrap/token revocation/CSRF/user isolation; offline progress conflict; extension package/API compatibility and failure; backup restore and upgrade/rollback. Record exact build, OS, filesystem, test fixture, steps and actual result; CI alone isn't platform qualification.

## WebUI MVP

1. Configure library and intake roles and browse grouped series and physical files. A folder serving both roles shares one scan and inventory.
2. Show file-backed covers with searchable series browsing. Use `cover.png` or the first readable CBZ or image ZIP page. Preserve files when an image or archive is unavailable.
3. Version SQLite migrations and provide a migration command and verification job. Report live scan stages and counts.
4. Search local files and metadata. Fetch basic manga and doujin metadata, record series, volume and chapter links, and show availability against known total chapters.
5. Read CBZ and image ZIP files right to left and resume on another signed-in browser. Count completed chapters against known totals and retain progress through moves of verified content.
6. Preview and confirm file moves and renames. Preserve content identity, prevent overwrite, and record operation and recovery state.

Build and validate each feature in a stacked pull request based on the preceding checked branch. The owner merges and tests them in order. Downloads and complex metadata scraping follow the MVP. A right-to-left layout is sufficient for the first reader. Managed rename and move workflows retain their storage qualification and recovery gates. [Remote reading](REMOTE-READING.md) · [Managed changes](FILE-ORGANIZATION.md)

## Series detail enhancements

Track the responsive series layout, More info dialog, library coverage and chapter browsing in the dedicated checklist. The checklist links to the interactive design reference and records data dependencies such as the release manifest needed to confirm missing chapters or volumes. [Series detail checklist](SERIES-DETAIL-TODO.md)

- [x] Move in-page editing panels into dialogs so editing metadata, coverage, folders, and file operations keeps the underlying layout and scroll position steady. Return focus to the action that opened the dialog and keep validation and unsaved changes visible while editing.

## Metadata enhancements

- [ ] Add opt-in automatic series matching with high-confidence criteria, provenance and manual review for ambiguous results. Keep confirmed matches and local overrides stable across scans.
- [ ] Support multiple metadata providers with per-server provider priority and per-series overrides. Record the source of imported metadata and let owners choose which provider to use when results conflict.
- [ ] Let owners set preferred title and metadata languages. Reading language, publication language and release attributes are tracked in the expanded release and preference work below.
- [ ] Support multiple alternate titles with language labels, use them in local search, and let owners choose the display title and which alternates appear in series details.
- [ ] Match volume files that only have a volume number using verified edition-specific volume-to-chapter manifests. Review gaps and conflicting editions. An aggregate AniList chapter or volume count cannot supply this mapping.

## Expanded catalog, duplicate and reader work

1. Stable work and chapter identity, ordered edition membership and the legacy crosswalk use the existing verified backup gate. Continue Windows, Docker and device qualification under MO-001 and MO-002. [Upgrade recovery](UPGRADE-RECOVERY.md) · [Identity and migration](RELEASE-IDENTITY.md)
2. Persist release provenance and manual overrides. Add bulk correction, a library-wide duplicate queue, persistent alternatives and full coverage previews. [Duplicate review](DUPLICATE-AND-TRASH.md#findings-and-persistent-alternatives)
3. Qualify managed-trash admission and restore before enabling configurable expiration and confirmed manual purge on supported storage. [Trash lifecycle](DUPLICATE-AND-TRASH.md#trash-records-and-lifecycle)
4. Extend the existing file picker, continuation and finish tile with deterministic preferences, verified chapter boundaries and cross-release page matching. [Selection and continuity](READING-CONTINUITY.md)

The backlog defines dependencies, PR boundaries, tests and existing implementation per task. Gather hosted and real-platform evidence as each slice lands. [Implementation backlog](EXPANDED-BACKLOG.md) · [Qualification requirements](EXPANDED-ACCEPTANCE.md)

### Publication structure refactor (separate implementation sequence)

- [x] Phase 0.1 (T01/T01A first slice): relocate the three existing parsing/discovery source files without changing their bytes; verify compile, Docker and packaging paths and RF01–RF09 parity gates. Hosted CI passed; [PR #149](https://github.com/desapoint/yomifold-server/pull/149) merged into main at `0067e52`.
- [x] Phase 0.2 (T01A): relocate scan orchestration, hashing, scan progress and the two scan-persistence partials; RF01–RF09 passed; [PR #150](https://github.com/desapoint/yomifold-server/pull/150) merged into main at `1292c88`.
- [x] Phase 0.3 (T01A): relocate eight publication-persistence partials; retain the already-organized release-metadata partial at its existing path; RF01–RF09 passed at `28088b7`; [PR #151](https://github.com/desapoint/yomifold-server/pull/151) merged into main at `3c8e537`.
- [x] Phase 0.4 (T01A): relocate two reader files and four reader-persistence partials; RF01–RF09 passed at `0422956` after Windows packaging retry; [PR #152](https://github.com/desapoint/yomifold-server/pull/152) merged into main at `effecfa`.
- [x] Phase 0.5 (T01A): relocate two intake-persistence partials and three existing endpoint files; RF01–RF09 passed at `0201ce1`; [PR #153](https://github.com/desapoint/yomifold-server/pull/153) merged into main at `6ad5f7d`.
- [x] T01B: qualify and merge the catalog and chapter-count correction. [PR #155](https://github.com/desapoint/yomifold-server/pull/155)
- [x] T02: qualify the shared publication parser, including the numeric-title correction, and verify indexed upgrade and reader parity. [PR #165](https://github.com/desapoint/yomifold-server/pull/165)
- [x] T03A1: persist offline indexed paths and root-qualified folder context. [PR #166](https://github.com/desapoint/yomifold-server/pull/166)
- [x] T03A2 branch qualification: scoped legacy evidence reads and typed archive-extraction storage passed hosted foundation and migration checks. [Source context and evidence](T03A-SOURCE-CONTEXT.md)
- [x] T03B: persist competing candidates, dependency keys, and versioned review history.
- [x] T03C: add exact T02 database upgrade, existing API and reader parity, evidence lifecycle and scoped lookup qualification. See the [T03 acceptance record](T03A-SOURCE-CONTEXT.md#t03c-qualification).
- [x] T04: extract intrinsic folder, page and ComicInfo evidence against the reader's ordered manifest. [Archive extraction contract and qualification](T04-ARCHIVE-STRUCTURE.md)
- [x] T05: run and cache extraction during scans, publish checked source revisions with the inventory, and retry files that change during the scan. [Scan-time archive evidence](T05-SCAN-ARCHIVE-EVIDENCE.md)
- [x] T06: compare archive, sibling, ComicInfo and edition evidence in the chapter map, with review history that survives rescans. [Chapter numbering review](T06-NUMBERING-REVIEW.md)
- [x] T07: compare and save chapter display titles from indexed releases, with source details and stale-review protection. [Chapter title review](T07-CHAPTER-TITLE-REVIEW.md)
- [x] T08: bind reader offsets to ordered manifests, preserve per-file positions, and fall back to the full file when a slice is stale. [Reader offset versioning](T08-READER-OFFSET-VERSIONING.md)
- [x] Use indexed archive page ranges when opening a chapter in the Web reader. [Chapter entry rules](WEB-READER-CHAPTER-ENTRY.md)

See [publication structure impact](PUBLICATION-STRUCTURE-IMPACT.md) and [progress](../progress.md) for the current scope and evidence.

The [December 11 publication layout plan](plans/plan-2026-12-11.md) adds independent release layouts, multi-asset page mapping, and shared reader and export behavior. Use the [implementation tracker](PUBLICATION-LAYOUT-IMPLEMENTATION.md) to distinguish merged work from additional acceptance gates.

### Planned reader types

- [x] Detect a series’ reader profile when it enters Library. Backfill existing Library series and check pending detection on reader open. Use **Default** when the metadata and page evidence are inconclusive. Manual series choices take precedence.
- [x] Configure Default, Manga, Webtoon and Western comics separately. Assign a profile from the series page. Manga initially follows the global reader settings and can be customized by turning off **Use defaults**. Webtoon starts in continuous vertical scroll at 60% initial reading width. Western comics starts in left-to-right paged mode. A saved series override takes precedence over its profile. Reader changes can still be tried for the current session.
- [x] Add a **Viewer mode** dropdown with **Paged**, **Vertical scroll**, and **Horizontal scroll**. Paged mode offers single pages and two-page spreads. Vertical scroll stitches consecutive pages into one strip that can be scrolled up or down. Horizontal scroll stitches pages side by side in the selected reading direction. Both scrolling modes load nearby images as needed and resume at the saved reading position.
- [x] Add a configurable initial reading width for vertical scroll. The strip starts at 60% of the available reader width and can be adjusted to show more of a tall page at once.

Tools includes volume navigation, Duplicates, Versions, intake routing, and guarded maintenance. Import grouping and splitting can queue against reviewed files during a scan. The update review shows the release changelog before installation. The confirmed Library admission and reset rules are documented separately. [Tools and intake](TOOLS-AND-INTAKE.md)

## Planned Mihon reader extension

- [x] Build a local beta APK for stock Mihon using the authenticated `/api/yomi/v1` catalog and streaming interface. Include browse, Latest, search, covers, and chapter and whole-volume reading with local progress. [MO-022](EXPANDED-BACKLOG.md#implementation-backlog) · [Extension setup](../extensions/mihon/README.md)
- [x] Add source connection settings and a revocable read-only server token. Keep library identities separate across server connections. Keep Yomifold Android on its built-in source when the extension is also installed.
- [ ] Verify signed installation, trust, connection, and upgrade in an unmodified Mihon release on Android. Keep beta testing local. Review community distribution after qualification and owner approval. [Acceptance gate A40](EXPANDED-ACCEPTANCE.md#functional-and-failure-cases)

## Planned server operations

- [ ] Let signed-in users save their own theme and accent when user accounts are supported. Use the server appearance as the default for accounts without an override. Use Yomi on sign-in and first run.
- [ ] Add opt-in scheduled updates for native servers using the selected stable or prerelease channel and an owner-defined maintenance window. Reuse the verified installer, graceful restart, and migration backup flow. Include a visible update history and defer installation during active file operations. Docker and Unraid updates are applied by their container manager.

## Decisions

The remaining candidates, including scheduled acquisition, torrent and Usenet integrations, automated media cleanup outside managed trash, household accounts, offline reading and external progress sync or tracker integrations, are deferred. [Approved scope](IMPLEMENTATION-DECISIONS.md#owner-feature-selection) · [Feature selection](FEATURE-SELECTION.csv)

The import-to-reading MVP is the implementation baseline for this expansion. [MVP baseline](NEXT-MVP.md)

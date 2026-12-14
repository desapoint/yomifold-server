# Publication layout implementation

The [December 11 specification](plans/plan-2026-12-11.md) preserves the historical audit and the expanded acceptance matrix. This tracker reflects the implementation after the spec's original baseline.

## Baseline

- Server `main` at `aefd9e5cfc457b27bd4f6c42cc1fb9c3b780cefe` includes PR #180 and migrations through `0094-cover-etags`. Its [server release run](https://github.com/desapoint/yomifold-server/actions/runs/48811269950) passed. The current branch builds on this code.
- Phase 0 and T01–T08 landed in the series of PRs linked in the [roadmap](ROADMAP.md#publication-structure-refactor-separate-implementation-sequence). T08 covers existing file-bound offsets and progress. The expanded T08 gate also requires the ordered sequence resolver from T17. Web chapter entry and manually mapped chapter starting pages landed in PRs #175 and #178.
- The T16 audit baseline is server `7120c2b42d4ff4a952f14203b70caf19d6ef2262` (PR #181) and Android `b41fe64bae63193454fe8a6fb7768863284b9f21`. The server baseline includes publication layout and Mihon export migrations `0096` and `0097`.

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

The Web reader starts at its verified chapter entry or saved position. Explicit chapter links and edition switches verify any needed cross-release alignment before choosing a starting page. Whole-file opens can defer optional alignment until the first visible images load, updating chapter indicators without moving the reader. Browser and mobile readers retain their existing full-file fallback when legacy offsets are stale.

## Release layout slice

Migration `0096-publication-release-layouts` ties a layout to the existing stable work ID. File release tags and canonical chapter associations remain in their existing stores. The work ID also identifies the implicit Default layout. Until an owner saves an explicit layout, existing catalog and reader projections remain available with their original IDs.

An explicit save records an immutable snapshot and a revision, then updates the indexed sequence and active source references in the same SQLite transaction. A Save spanning several edited releases either publishes the entire batch or leaves every revision as it was. Normal pages and Extras have independent sequences. A chapter may use noncontiguous pages from several published assets in the selected series. Each page remains bound to its own archive manifest. Sequence URLs require the active revision and current access to the source. Managed deletion and duplicate quarantine exclude files used by saved layouts. Save rechecks source availability and blocks an active deletion or quarantine. A custom layout can be retired without touching its source files or earlier snapshots.

The Library chapter and volume map exposes layout editing under **Editions → Manage release layouts**. It supports independent layout and structure copies, ordered page assignments, Extras, per-release drafts, explicit saves, session undo/redo and loading earlier revisions into a draft. Auto-map previews already-proved chapter ranges from the same reader evidence and leaves unmatched pages in the source. It reports competing assignments and edits only the draft. File and edition coverage editors remain available. The visible Tools label and canonical URL use Releases, and legacy Versions URLs still resolve.

## T16 release consolidation

| Existing data and consumers | T16 compatibility and conversion |
| --- | --- |
| `release_tag` (`0017`, `0035`, `0043`, `0063`) holds per-content language, colour, censorship, edition, group, source type, evidence and edit revision. Import, Tools filters, the reader alternative menu and duplicate review use these properties. | Preserve the rows and their provenance. Project unanimous language, edition and group into the unsaved Default. Conflicting and source-specific values remain attached to their files. Active Web clients call `/api/releases`. The same handlers serve the earlier `/api/versions` routes for older clients. |
| `import_release_draft` (`0069`) stages the same tags for a particular file and content ID. File confirmation promotes the chosen values into the published catalog. | Keep staging and promotion on the existing path. The Default uses published associations only. |
| `catalog_work`, aliases and redirects (`0055`), `canonical_chapter` (`0036`), `edition_volume_manifest` and `edition_volume_release` (`0012`), and `chapter_volume_link` (`0045`) connect existing files and publication structure. | Keep the work ID as the stable Default ID. Use indexed page order and existing verified chapter spans, including complete manifest-bound manual starting pages. Keep pages outside verified spans in their existing archive order in the normal sequence. Competing sources remain available in the editor and file reader. |
| `publication_release`, its revision snapshots, source associations and page sequences (`0096`) are already keyed by work and release. | Use the existing schema for an additive compatibility projection. Edition, group and cover are optional in the JSON snapshot, so older saved releases load without a rewrite. Name, publisher and description keep their existing fields. A release cover points to a manifest-bound source page and uses the same source validation and deletion protection as the reading sequence. |
| `reading_progress`, `canonical_chapter_state`, file reader URLs, Yomi Android's `YomiServerConnection` and Mihon's extension use the existing file or opaque chapter IDs. `mihon_release_export` and `mihon_release_entry` (`0097`) already support opt-in export. | Keep existing IDs, progress, preferences and mobile endpoints. The editor starts with a reproducible revision-zero draft and stores its metadata and page order only on explicit Save. The active Default cannot be retired. Switching native readers to the shared release layout remains a later gate. |

The initial projection prefers an available whole-volume or broader reviewed source for competing coverage. It leaves unavailable archives and sources beyond the existing 16,000-item editor limit in the source list. Old files without a persisted manifest use the existing verified indexing path on demand. There is no second data migration or startup re-index. RL01 exercises the upgrade, manifest-backed layout order, legacy route compatibility, source metadata and cover overrides in the existing T08 integration suite.

## Mihon export slice

A series can opt into exporting one saved release layout to token-authenticated Mihon clients. Export order and numbering are separate from Web and Yomifold Android preferences. A chapter's opaque ID stays stable while its layout revision changes. Stale page URLs are rejected and the refreshed chapter manifest supplies the current revision. Normal pages outside chapters are available in a separate reading entry. The extension's existing wire format carries the sequence without an APK change.

Local API smoke covers legacy catalog parity, cookie-versus-token scope, exact cross-archive bytes, supplementary pages, stale revisions, stable IDs and switching back to the existing catalog. T10 also verified that stock Mihon's default source sorting keeps the server's custom chapter order and that the exported chapter shows its reordered physical pages.

## T17 ordered sequences and correspondence

Migration `0098-release-page-occurrences` indexes each occurrence by its stable layout item ID and backfills existing saved layouts without changing their revisions. Web and Yomi resolve the same authorized ordered sequence, keyed by release, node, Extras and revision. The reader checks the manifest named by the reference before sending image bytes or accepting a conditional request. Missing sources leave the affected sequence unavailable. Valid source files remain accessible through their existing reader entries. Moving an occurrence preserves its identity and page role, while duplicating a layout creates separate occurrence identities over shared archive pages.

Chapter correspondence records a reviewed contiguous list of release occurrences and a portion of a known canonical chapter span in a specific source manifest. A complete canonical span can be split across release chapters, and one release chapter can contain portions of multiple canonical chapters. Verification uses the existing canonical chapter IDs and verified source spans. Changed page membership or order and changed source evidence leave the affected review unresolved. A release-specific chapter can be explicitly marked exclusive. The overview separates actual release chapters and pages from work-wide distinct canonical counts, and only calls a canonical span covered when reviewed portions cover the whole of one reference span. Reading progress and cross-release position transfer consume these contracts in the later reader tasks.

The Library layout editor can preview the saved order at series, volume, chapter and Extras scope. It supports moving a contiguous range, optional ComicInfo/manual page roles, copying the layout independently and reviewing correspondence against a source with verified chapter boundaries. The combined reader regression covers RL06–RL10, RL16–RL17 and RL29 API and storage behavior, including a populated 0097 upgrade, noncontiguous mixed archive and loose-page assembly, independent layout revision and lost source or stale manifest. Chromium exercises range drag, copy, role editing, the correspondence form and saved Web preview. Full reader navigation and per-user progress remain in the expanded T08, T09 and T21 work.

## Expanded T08 Web reader

Chapter links open a verified bounded reading window when one exists. Saved release layouts use the T17 ordered sequence, with chapter windows and separate runs for normal pages between chapters. Existing full-file links retain physical page order and their previous reading state.

Mapped reading stores a separate owner-scoped resume keyed by the stable chapter or layout window. A saved logical position resolves through its occurrence and exact physical page. A verified legacy position can seed a mapped window only when that same page is in its bounds. Missing bounds, stale saved pages and unavailable mapped sources take the reader to the authorized full file. Completion updates only fully verified canonical chapters in the opened window. Progress in other windows and the full-file resume retain their own records.

Migration `0099-reader-mapped-progress` adds logical position and idempotent event tables without rewriting the physical progress records. The reader integration suite verifies next chapter within one archive, exact scoped pages across mixed sources, isolated completion, verified release switching, stale URLs, full-file fallback and recovery through restart and database upgrade. Chromium exercised chapter navigation, resume and stale-layout fallback through the full reader.

## T09 Yomi virtual chapter registry

The Yomi v1 catalog persists its projection from published work associations, verified chapter spans and indexed manifests. Current projections require no archive opens. Legacy archives without a manifest use the existing verified indexing path when first needed. A registry entry keeps its opaque ID across metadata edits, verified remaps and range corrections in the same source. Each changed range receives a new integer revision.

Legacy IDs are retained when the stored manifest proves the same range, or when an older ID without a stored manifest can be reconstructed from an exact current span. Unverified aliases and retired entries remain identifiable and are listed in an owner-only audit. Old range revisions are rejected. An incomplete layout can list its full archive separately from any verified chapters.

Migration `0100-yomi-virtual-chapter-registry` preserves existing aliases and backfills the catalog on demand. The server tests cover upgrade and restart, stable IDs across a rename and a boundary correction, exact page bytes, revalidation, ambiguous legacy IDs, removal, token revocation and catalog reuse without archive I/O. Explicit Mihon layout exports validate every published source before listing an entry. The T10 emulator checks below exercise the published clients against this API.

## T18 Draft publication mapping

The publication mapping workspace uses the saved release layout and the existing batch save as its persistence contract. Source panels use indexed manifests and exact page assignments. Auto-map accepts scoped source ranges and destination context and proposes changes from verified spans. Proposals and unsaved history stay in the editor until Save, which still validates file membership and manifest revisions.

Open **Map pages** from the Library series menu or a file's mapping action. The page review opens in Simple mode. **Advanced** opens the release workspace with mapping, correspondence and management views, adjustable source and destination panels, paged trees, lazy thumbnails, assignment filters for the inspected source, and reciprocal locate. Positional and Extras actions share the manual placement path. A cross-release Move identifies one source release explicitly and updates both drafts in a single undoable action. Saved revision restore loads a draft for review before a new Save.

The Linux T18 integration test exercises draft-only Auto-map, nested source paths, selective scope, conflicts and reviewed continuation, authorization and stale manifests, stable sorted chapter labels, and exact page bytes after Save. Chromium exercised the mapping views, drag/drop conflict handling, undo/redo, source filters and reciprocal locate on an actual running server. The full large-library workload remains in T13.

## T11 Library publication review

The Library shows progress against the reported total when available. Chapter rows based on that total can be marked read or unread. Those marks are saved per reader and follow the entry when its number changes. Matching identified progress counts once. The Chapters list supports renaming one entry or shifting following provisional whole numbers. A shift that would move a confirmed label is rejected. Owned and known-missing counts still use identified chapters. An explicit volume assignment saves reviewed membership, and Publication mapping can create empty chapter destinations across an editable range before files or pages are mapped. Source labels come from the saved chapter-total field, including when it came from a different provider than the series title. The [two-panel layout reference](https://chatgpt.com/space/page_3ab87cf2eefc819198a7e21c6bbaca70) informs the publication mapping workspace reached from Library review.

The Library opens publication mapping directly from a series or with a file or volume selected. The source panel offers entire-series, current-file, selected-files and volume scopes. The mapped panel can focus on linked destinations and its search still reaches the full release structure. Folder drags operate on the visible results. A single source page can be enlarged on demand. File association review adds search, coverage filters and bounded pages while retaining draft edits across those views. Chapter titles can be edited from the assignment view, alongside the existing identity, volume and page-boundary editors.

A Chapter 0 backed by local file evidence occupies one reported slot when the final provisional slot has no confirmed chapter or saved numbering or progress. Existing chapter numbers and saved slots retain their identity. The volume overview uses the chapter catalog alongside file coverage and links to the Library's reviewed and provisional chapter list. **Chapter and volume management** also has focused views for file associations, verified editions and chapter identities. The Library's chapter and volume lists can open the chapter assignment form directly.

The CP01–CP03 checks cover volume-only series, precise chapter labels, bounded chapter pages and updates to the reported total. Metadata regressions check that the shown source follows the saved chapter-count field after both manual edits and provider review.

## T19 Release assignments in Import and scans

Import stages release choices against reviewed file identities. A successful series confirmation consumes those choices in the same database transaction as the file associations. New releases are grouped by the target work and carry a stable draft intent across retries and partial confirmations. Default remains implicit for unassigned files. Confirmed release assignments follow verified renames and managed transfers, and a replacement file never inherits the previous bytes' assignment.

Existing release layouts retain their saved order and page references. Files assigned to an alternate release are excluded from the generated Default. Assignment and page mapping are independent, so a file can be accepted with unknown chapter or volume data and remain available in the full-file reader. The mapping editor can use the same verified Auto-map service to review the newly assigned sources.

The T19 integration fixture exercises partial and bulk confirmation, retries, managed transfer, quick and full scans, and rejection of stale release choices. It verifies that the reviewed layout and its exact page bytes survive these operations. Chromium exercised the per-file and bulk controls, reloading saved drafts, and previewing Auto-map from the assigned-file scope.

## T20 Release deletion

Release management previews the saved layout and associated source files before deletion. The default action retires the release and keeps all files. The separately selected trash action applies only to eligible sources in the current library folder. It rechecks release revision, cross-release references, exact indexed content and physical file identity before journaling recoverable moves. Saved revision history and reading progress are retained. A release selected for Mihon export must be switched out before it can be deleted.

The T20 regression covers one-page Extras references, explicit assignments without mapped pages, generated Default sources, duplicate paths, external hardlinks, a new reference added after preview, folder permissions and trash restore. Chromium verified that the mobile-width dialog defaults to keeping files, Cancel changes nothing, and an explicit trash request reports the protected and moved archives.

## T22 Release correspondence and management

The Library opens each release workspace directly. Publication mapping edits page placement, correspondence reviews canonical chapter portions, and release management owns metadata, duplication, summary counts, revision history, Mihon export and the protected deletion preview. All three views share one draft and the same explicit Save.

Manual numbering and page mapping are optional. **Group files** uses automatic numbering where the title provides evidence. **Review numbering** opens the optional preview. Confirming files without a release choice uses Default. The Library and mobile catalog can open full archives when chapter numbers or page mappings are missing. A previously selected layout with no reading pages falls back to the regular archive catalog.

Use **Assign to volume** in the Library file menu or **Attach file** on a volume row. **Assign and read** opens the full archive in file order and uses its saved reading position. An additional file becomes an alternate unless you choose **Use this file by default**. Use **Refine mapping** to browse the archive in reader order and review individual pages or folders. In Import, entering a volume alone associates the archive with that volume in the Default release after publication.

The **Place pages** panel keeps the selected file, range, destination, and assignment action together. On narrow screens, use **Source files** and **Release layout** to switch between the two lists without clearing the current range. **Manage release → Release details** saves optional censorship, color, and source type in the release revision. **Source file tags** edits the attributes of individual archives and supports editing all selected sources in one operation.

The default **Map pages** view uses the detected archive order and loads thumbnails as you scroll. The sidebar follows volumes, file paths, and nested archive folders. Switch between **All files** and **Selected file** without closing the review, or set **Previews per row** to change thumbnail size. **Start chapter here** saves the start immediately and suggests the next number from the closest previous chapter. You can edit the number inline to account for missing chapters. Archive folders can provide both bounds of a chapter or be marked as extras.

A chapter start makes the chapter available in the Library immediately. The count stays unknown until a folder range, existing matched range, consecutive reviewed start, or explicit chapter ending establishes where it ends. On the last marked chapter's starting tile, **End at last page** includes the remainder of the archive. Use the same control to clear that ending. Hidden pages and extras stay visible in the review but are skipped in default reading. Page reviews bind to the verified archive manifest, and saved whole-file reading positions remain physical page anchors.

Under **Advanced**, expand an archive to browse its nested folders and pages. Drag a folder to assign the pages it contains, or drag a whole archive from its file row. Check rows to select multiple items and Shift-click another checkbox to extend through the rows shown in that list. The release tree nests chapters and Extras under their volume or chapter. Use **Add chapters** on a volume row to add one chapter or a range to that volume. Each branch checkbox selects the mapped pages below that branch. Select a destination and use **Move selected pages here**, or remove the selected assignments. Both actions update the draft and support Undo.

To assign several archives, check the files, a folder, or **Select all listed files** after filtering. Choose one destination and use **Assign**. On desktop, dragging any checked file carries the selection, and dragging a folder places its listed files. The editor puts files in natural filename order, retains page order within each archive, and clears a fully placed batch. Use **Save release layout** to commit the draft.

For a file with multiple chapters assigned, **Set chapter starts** lets you pick the first archive page of each chapter, counting covers and extras. In **Release correspondence**, preview the endpoints on both sides of the link before saving. Linux Chromium checked volume-only Import, desktop drag-and-drop and range editing, chapter mapping replacement, and mobile start-page and correspondence pickers. The T18 regression verifies that a saved volume without chapter nodes serves every page in archive order.

Correspondence searches and pages through actual release chapter nodes, identifies unmatched and exclusive chapters, and compares saved canonical evidence from another release. Verified portions can seed a whole-chapter or partial link. Split and combined chapters retain separate local nodes and canonical coverage. The comparison can open a specific chapter in its effective mapping release while keeping both drafts.

Management separates release counts, work-wide canonical counts and the reported metadata total. A new release can start empty or copy a full layout, structure only or selected chapters and their assignments. The read-only draft preview uses the same availability and correspondence checks as saved coverage. Unmapped sources assigned through Import contribute indexed page totals, and unavailable sources and unknown totals are reported separately.

The reader and Import regressions check verified comparison evidence, split and combined links, exclusive and missing nodes, draft previews without writes, and counts for assigned sources without mappings. Chromium exercised the Library entry points, duplicate independence, link review and mapping handoff at desktop and mobile widths.

## T21 Release-aware reading

The server slice adds an owner-scoped reading preference for saved layouts, reader switching through verified page anchors, and explicit start/resume choices when no exact position is available. A chapter-only switch between saved layouts uses their verified correspondence to resume the previous layout at the boundary. A fallback opened from a Library chapter requires a complete verified counterpart and follows the configured priority when set. Reading positions stay scoped to their layouts, and starting over displays page one without clearing saved positions.

The opt-in native reading API exposes saved layouts in their reading order under owner authentication. Each chapter or direct reading run has its own stable route and a revisioned page manifest. The API shares the Web release preference and uses the same verified correspondence for exact page switches. Mihon tokens continue to use the independent export.

The Android integration uses a separate reader session for saved layouts. It keeps release positions locally and uses the existing chapter feed, chapter records and downloads. A switch without a verified page match requires the reader to confirm opening the target's saved position. The Android 15 [release-switch run](https://github.com/desapoint/yomifold-android/actions/runs/48945889661) passed the chapter-only return in the classic pager, webtoon reader and experimental pager.

## T10 Mobile compatibility

The [Android 15 emulator run](https://github.com/desapoint/yomifold-server/actions/runs/49061663591) passed R17 and R18 against the published Yomifold Server snapshot from PR #193. It used synthetic pages and isolated app storage with the published APKs.

- Stock Mihon 0.21.3 with Yomi Server extension 1.6.3 browsed and refreshed the catalog, downloaded all three pages of a bounded chapter byte for byte, and reopened it offline at page 2 with the image cache cleared. The same emulator verified the independent export's chapter order and reordered physical pages.
- Yomifold Android used its built-in source and passed the same reading, download, refresh and offline tests. The test installed beta `0.1.0-beta.2026121201` over `0.1.0-beta.2026120501` with the download and local position already saved. After the upgrade, one chapter entry remained and offline playback resumed at page 2.

## T12 Duplicate and publication lifecycle

Duplicate review uses canonical chapter IDs when resolved, so reviewed aliases share a comparison and distinct chapter identities can keep the same displayed number. The archive inspector shows verified page ranges and pages outside those ranges. Chapter-level deletion protects shared archives. Exact-copy quarantine still checks both physical files, current assignments, hardlinks, and saved layout references.

Confirmed Import files can transfer before their numbering is known. Unnumbered archives keep their original relative path in the transfer proposal. Catalog resets and root removal invalidate their mobile projections while retaining prior link IDs for matched source pages. Import evidence reset removes archive extraction for exclusively pending content so the next scan extracts it again. Full reset clears mobile projections, virtual entries, provisional numbering, and provisional reading marks. Reading-progress reset clears provisional reading marks for the current owner and preserves reviewed numbering.

The T12 integration test covers canonical alias matches, duplicate decision invalidation, verified decimal chapter ranges, and shared archive protection. T19 covers transfer and restore without numbering. T08 covers stable chapter URLs through renames and retirement after a folder changes role or loses the archive. The foundation reset test checks that the backup retains the provisional state cleared by the full reset.

## Remaining gates

- [x] T10 and T21 emulator qualification for preserved local progress and downloads, chapter-only continuation and the stock Mihon export.
- [ ] T13–T15: authorization and performance measurements, upgrade validation, documentation and audit export.

# Proposed architecture

The approved baseline uses .NET 10 / ASP.NET Core, React/TypeScript and SQLite in local appdata. One primary on Windows or Linux, including Unraid Docker, owns the main library, scheduling and progress validation. Android, Windows and Linux connect as clients. The shared WebUI is the initial client candidate. [Approved baseline](IMPLEMENTATION-DECISIONS.md) · [Server and client responsibilities](REMOTE-READING.md)

```mermaid
flowchart TD
 B[Android / Windows / Linux clients] --> A[Primary server API]
 B -. Optional subscriptions .-> E[Other server libraries]
 A --> M[Staged validation and import]
 A --> L[Library and catalog]
 A --> R[Reader and progress]
 A --> Q[Persistent scheduler and queue]
 Q --> S[Authorized source adapters]
 S --> X[Suwayomi extension engine]
 Q --> I[Indexer / download client adapters]
 Q --> M
 M --> L
 L --> F[Portable media files]
 R --> F
 A --> D[Local database]
 Q --> D
 A --> T[Trackers and notifications]
```

Modules: catalog, scanner, file organizer, duplicate index and resolution planner, import planner, policy/scoring, queue, reader, auth, progress, integrations, diagnostics, backups. Start modular monolith; Suwayomi is the proposed isolated extension service, optional external clients. Versioned adapter contracts: metadata lookup; source search/list/fetch; extension install/configure; indexer search; download submit/status/cancel; import plan/commit; progress and notifications.

Use stable work and chapter IDs with exact numbering, edition-specific mappings and volume membership. Store physical locations, verified content identity and release records separately. Version release coverage and page boundaries independently. Preserve progress during moves and retain provenance with associations. Users have independent progress and permissions, and jobs support retries and idempotency keys. [Catalog identity](RELEASE-IDENTITY.md) · [Reader mapping](READING-CONTINUITY.md)

## Series artwork

Scanning saves the automatic cover for each Import group in the catalog. Publishing a single group keeps that choice. When several groups are associated with the same Library work in one root, the catalog stores one automatic choice for their combined releases. Scans, association changes and coverage edits update the affected choices in the same transaction. Library lists and cover requests can read the saved digest through any published group key. Explicit cover preferences still take priority. The database migration backfills the saved choices for existing installations.

Cover responses reuse an ETag calculated from the encoded bytes when the image is saved. Local artwork and explicit cover preferences persist the tag alongside the encoded image. The in-memory provider cache retains the tag with the encoded rendition. Existing saved images receive the same ETags during upgrade, so browser revalidation continues to work.

Published Library cards use each cover's revision in its URL. Unchanged artwork retains its URL across scans, and a matching conditional request can return the saved ETag without loading the encoded image. The Library uses one filtered series result for the total and current page. Within a scan, loose-image folders reuse page digests during verification when the filesystem can prove the page has stayed unchanged.

The Library cover grid requests a smaller rendition with its own ETag. The server generates it from stored artwork on the first request and caches it alongside the source. Full-size previews use the normal cover endpoint.

Page review saves visible-page counts and merged excluded ranges for the active archive manifest. A confirmed chapter range has a saved visible count. A chapter start without a known ending can be used for navigation and has an unknown count. Reader views and the catalog use the saved evidence, while file inventory shows the physical archive count. Upgrades rebuild these counts from saved manifests and review marks without changing physical reading positions.

Simple page mapping previews chapter renumbering before saving. An optional shift follows reviewed starts in file and page order until numbering restarts. Gaps, decimal order and established page boundaries are preserved. The server checks the saved review revisions and commits all changed labels together with their updated counts.

The enlarged page preview uses the same chapter and reader visibility controls as the page tiles. Its page slider stays within the current file, while Previous and Next follow the source list across files. Closing focuses the last previewed tile. Page outlines repeat through six colors and keep the same color on both sides of a reviewed continuation.

Simple and Advanced edit the same revisioned draft for the selected release. Switching views keeps unsaved changes and the undo history. The generated Default incorporates compatible archive reviews, including resolved boundaries across files. Automatic continuations compare release assignments, edition names and languages. Existing saved layouts keep their page and chapter identities. Readers can seed a new release position from an exact physical page saved by the legacy reader.

Simple page mapping follows the selected release's page order. Adding a chapter start can close an earlier open chapter at the preceding page when both belong to the same edition. If the suggested number overlaps a following chapter, enter a different number or preview and confirm a shift before adding the start. Removing a start can continue a compatible preceding chapter. Explicit endings remain independent. A chapter start without an established ending stays visible in the layout while the whole volume remains readable. The archive cover is the initial Chapter 1 start in an unreviewed Volume 1. A reviewed start or a removed archive start takes priority. Absolute chapter numbers are the default, with an optional relative view within each volume.

The Files tab shows page mapping coverage for the selected release and verified volume membership for chapters linked to each file. A start without an established range is labelled explicitly. The editable file assignments describe which volume and chapters a file contains and can be reviewed without changing page placements.

## Provider source organization

Provider modules and shared service clients live at the root of `src/MangaOrganizer.Server/Providers/`, while capability-specific adapters live under the corresponding capability directory. `ProviderModules` registers each service once, the registry reports its implemented typed contracts, and endpoints are grouped under `/api/providers/{capability}`. Library-owned metadata workflows and persistence are grouped under `Library/Metadata/`, and shared embedded XML parsing under `Media/Formats/ComicInfo/`. Generic metadata workflows use the registered capabilities; the authenticated WebUI receives module-owned presentation rather than duplicating provider lists. Future capabilities require their own approved implementation. See [Provider source organization](METADATA-PROVIDERS.md).

## Publication structure source organization

`src/MangaOrganizer.Server/PublicationStructure/` owns publication parsing and discovery independently of scanning. Phase 0.1 is a source-only relocation, with no new parsing or detection behavior:

- `Parsing/BookNumbers.cs`: existing number parsing, exact normalization and sorting, and cover ordering helpers.
- `Parsing/SeriesSuggestions.cs`: existing title grouping and filename chapter suggestions.
- `Discovery/Archives/VolumeChapterDetection.cs`: existing filename-range and archive-folder chapter discovery.

All three retain the `MangaOrganizer.Server` namespace, type names, accessibility and source contents. The SDK project compiles nested C# sources; the Docker context explicitly includes the publication-structure source tree.

Scanning, intake, coverage and reader consumers continue calling the existing types. Parsing is deterministic and does not perform media I/O; archive discovery uses the existing ordered `ArchivePages` access. Storage and HTTP endpoints retain their current contracts. These folders describe responsibility, not a new assembly or enforced dependency layer.

Phase 0.2 organizes the existing scan orchestration and persistence separately:

- `Scanning/`: `LibraryScanner.cs` (enumeration and root/path validation), `LibraryScanQueue.cs` (scheduling, pause/stop/resume and cancellation), `LibraryFileHasher.cs` (verified digests and reusable evidence), and `ScanProgress.cs` (scan state and snapshots).
- `Storage/Scanning/`: `LibraryStore.Hashes.cs` (staged hashes and cache reuse) and `LibraryStore.ScanCheckpoint.cs` (persisted scan plans, digests and snapshots). Both remain partials of the existing LibraryStore.

The scanner delegates archive evidence discovery to the existing publication structure code; it does not own publication rules, reader sessions or mobile APIs. Shared root/path validation remains callable by other modules. Scan persistence retains its existing SQL, transaction boundaries, checkpoint format and publication semantics. These moves do not split the mixed scan/publish methods in `LibraryStore.cs` or alter service registration. All files retain the existing namespace and assembly. Docker explicitly includes the two nested source trees.

Phase 0.3 groups existing SQLite publication persistence under `Storage/PublicationStructure/`:

- `LibraryStore.ChapterIdentities.cs`, `LibraryStore.CanonicalChapterState.cs`, `LibraryStore.WorkIdentity.cs`: existing canonical identities, equivalences, mapping previews/transactions, completion and preferences.
- `LibraryStore.ChapterCatalog.cs`, `LibraryStore.FileCoverage.cs`, `LibraryStore.Editions.cs`, `LibraryStore.FolderChapters.cs`, `LibraryStore.SeriesChapterMap.cs`: existing catalog projections, coverage edits, edition membership, folder-derived chapter staging and reviewed chapter-volume links.

All remain partials of the same LibraryStore and retain their existing namespace, SQL, transaction boundaries, DTOs, migration callbacks and behavior. The storage folder owns indexed projections and transactional persistence, not a second independent parser or catalog. Existing scanning, review and reader consumers continue using the same methods. `Library/Metadata/Publication/LibraryStore.ReleaseMetadata.cs` stays at its established metadata location (PR #148), together with the publication metadata refresh workflow; do not move or duplicate it merely to match the older tree. This is an explicit current-HEAD exception to the proposed layout. Docker includes the new storage tree.

Phase 0.4 separates the existing reader orchestration from reader persistence:

- `Reading/`: `BookReader.cs` (verified source selection, ordered page manifests and page cache) and `BookReader.Continuity.cs` (existing chapter spans, alignment discovery and resume position calculations).
- `Storage/Reading/`: `LibraryStore.Reader.cs` (reader sources, progress and delivery state), `LibraryStore.ReaderContinuity.cs` (chapter alignment and virtual-slice persistence), `LibraryStore.ReaderContinuation.cs` (existing reading sequence, gaps and handoffs) and `LibraryStore.YomiReading.cs` (published metadata lookup and reader-token persistence).

Reading consumes existing indexed coverage and canonical chapter identities, rather than defining another publication catalog. Both reading and discovery keep the shared ordered media implementation; no decoder, page-order revision, content or virtual-page identity, cache, progress, authentication or route changes are introduced. Preserve the partial relationships, namespace, assembly and existing contracts. Reader endpoint relocation belongs to Phase 0.5 below; reader preferences/profiles/detection and shared media remain outside this approved move scope. Docker explicitly includes both reader source trees.

Phase 0.5 organizes the final approved intake-persistence and transport files:

- `Storage/Intake/LibraryStore.ImportCoverage.cs`: existing import coverage drafts, reviewed staging and publication of decisions.
- `Storage/Intake/LibraryStore.IntakeNumbering.cs`: existing numbering preview, inferred values and revision-checked numbering writes.
- `Endpoints/ChapterEditionEndpoints.cs`, `Endpoints/ReaderEndpoints.cs`, `Endpoints/YomiReadingEndpoints.cs`: existing publication review/catalog, WebUI reader and Yomi v1 HTTP contracts, validation and authorization.

The two storage files remain partials of LibraryStore. Intake continues to consume the shared publication parser and indexed evidence; existing review, revision checks, approval and file-operation boundaries remain unchanged. Endpoint registration, route templates, DTOs, authorization, antiforgery, reader-token validation, virtual chapter identity, physical page offsets and response serialization remain unchanged. The transport layer calls the existing store/reader methods rather than creating a separate publication catalog. No new intake domain service, media mutation, provider change or unrelated endpoint move is introduced. Existing intake grouping, review, split, rules, naming, reset, import draft endpoints and other modules stay at their current paths. Docker includes both new source trees.

This is the final source-only relocation slice, not a functional implementation. Phase 0 is complete only when all five slices meet RF01–RF09 and are merged; the next independent functional task is T01B (catalog/count correctness), then T02A (bounded numeric-title grammar correction). See the [impact and move manifest](PUBLICATION-STRUCTURE-IMPACT.md) and [implementation progress](../progress.md).

### Reuse-first publication implementation gate

After T02 qualification, remaining publication work must satisfy the [reuse-first complexity gate](T03A-SOURCE-CONTEXT.md#reuse-first-complexity-gate-owner-directed-applies-to-t03-and-subsequent-publication-work). Audit existing ownership before adding tables, services, caches or writers; reuse parsed results for identical contexts, evolve the existing detector and reader slice infrastructure, and keep one authoritative catalog. T03A1 remains an independently qualified offline source/context slice. Before T03A2/T03B, document reuse/extend/new/defer decisions and preserve all owner-plan requirements, competing evidence, reviewed mappings and identity/progress safeguards. Separate behavior-preserving consolidation from functional changes; verify parity and measure actual savings rather than imposing arbitrary code or table counts.

## WebUI design requirements

- Use Tailwind CSS for new and updated WebUI styles. Define shared colors and breakpoints in the Tailwind theme. Keep layout utilities with the component they style and centralize shared rules.
- Use Lucide for interface icons. Keep visible labels on navigation items, hide decorative icons from assistive technology and give icon-only controls an accessible name.
- Reuse React components for repeated controls and layouts. Extend them with named style variants, optional icons, native element props and composable content as needed. Keep semantic elements, visible keyboard focus and responsive behavior across variants.
- Use the shared accessible select for dropdowns. Keep action buttons at their intrinsic size and wrap action groups when horizontal space is limited.
- Use one set of destinations for the desktop sidebar and the compact phone navigation. A future Android app shares the destinations, labels, matching review and reader interaction patterns. Both clients use the primary server's library identities and progress state. [Client responsibilities](REMOTE-READING.md#server-and-client-responsibilities)
- Give each WebUI view a normal path and keep reader context in the query string. Browser history, refreshes and shared links open the same view. Migrate old hash bookmarks on the client. The server serves the application shell only for WebUI routes, and the one-time setup credential stays in the fragment of `/setup`.

Use the INK//SHELF palette, shared shell, and screen patterns for the functional WebUI and upcoming reader. [UI design](UI-DESIGN.md)

## File organization and duplicate management (required)

One physical-file inventory and fingerprint index serves scanning, importing, renaming and deduplication. Read-only discovery proposes actions. The primary’s executor revalidates identity, resulting coverage, mounts and destination state before mutations. Journal operations and stage cross-filesystem copies. The expanded executor publishes to managed trash, supports restore and limits expiration to committed, deliberately trashed entries. The primary remains the sole mutation authority. [Inventory and file operations](FILE-ORGANIZATION.md) · [Trash and duplicate rules](DUPLICATE-AND-TRASH.md)

## Proposed Unraid library layout

| Host example | Container | Purpose |
| --- | --- | --- |
| /mnt/user/appdata/manga-organizer | /config | local DB/config/backups/cache; suitable local disk, not SMB/NFS |
| /mnt/user/data | /data | common mount for library/downloads |
| /mnt/user/data/media/manga | /data/media/manga | library, read-only adoption initially |
| /mnt/user/data/downloads/manga | /data/downloads/manga | completed downloads |
| separate engine appdata | engine config | Suwayomi isolated data |

Single /data mount permits hardlink attempts only on same real filesystem; verify actual Unraid storage/share behavior, explicit copy fallback. Example UID/GID 99:100, umask 002; no recursive permission changes. Proposed configurable port 8787; LAN first, HTTPS proxy remote, no default password. amd64 first, arm64 after qualification, Community Applications XML after image works. No placeholder Compose or fake image.

Windows: installer/portable proposal, AppData config, chosen roots, loopback default, optional tray, long/UNC paths, case collisions/locks/reserved names. Remote client uses TLS and protected tokens; no live SQLite on SMB. Suwayomi external or managed process for local mode subject to packaging test. Offline client cache separate; explicit progress conflict handling.

## Safety

The WebUI keeps the antiforgery request token in memory and shares one pending token request within a tab. Sign-in and sign-out clear the token across open tabs on the same origin. A validation or authorization rejection clears its token for the next action. The server validates each protected request, and retries remain explicit user actions.

The WebUI uses `/healthz` to check the running server every five seconds in visible tabs and every 30 seconds in hidden tabs. Failed checks retry after two and ten seconds respectively. Bringing a tab to the foreground triggers an immediate check. The health response carries the current in-memory appearance revision. Tabs fetch appearance settings at sign-in, after a revision change, or after reconnecting. Successful saves prompt other tabs on the same origin to check for the change immediately.

Preview adoption and rename, opt in each managed root, and verify staging before no-clobber publication. Protect hardlinks and page provenance with durable jobs. Reject traversal, oversized resources and symlink escapes. Missing and unexpectedly empty mounts fence mutations. Require consistent database, config and identity backups and rehearsal for incompatible upgrades. Run non-root where supported, use scoped auth and CSRF/host validation, protect secrets, mask logs, validate outbound URLs and enforce source limits. Review licenses before using external data, models or code. [Upgrade recovery](UPGRADE-RECOVERY.md)

## Pass 7 packaging constraints

[Deployment qualification](source-audit/DEPLOYMENT-QUALIFICATION.md) compares Windows native tray and Electron wrappers, Docker runtime permissions and target fixture gates. Proposed port and framework remain unapproved. DB local appdata; explicit nonroot runtime and no recursive media chown; one data mount for eligible hardlinks, verify actual filesystem; signed installer/update and artifact-specific SBOM before release. All tests not run.

T03A1 adds offline indexed path/context snapshots without a catalog cutover. See [source/context schema and ownership](T03A-SOURCE-CONTEXT.md). Typed extraction, durable alternative groups and reconciliation remain separate slices.

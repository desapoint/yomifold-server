# Mihon-compatible extension integration (required)

User requirement: download through extensions made for Mihon/Tachiyomi and supported by Suwayomi. Reference [SW and MH](../REFERENCES.md); compare UC extension UI, MK optional Suwayomi and KK direct handoff. No specific third-party repository selected. Extension availability/compatibility varies; no promise that every APK works.

For reading a Yomifold Server library from stock Mihon, see the [standalone Yomi Server source](REMOTE-READING.md#standalone-mihon-extension).

## Revised owner direction

A Yomifold-managed, bundled private worker is now the intended direction; the Android app should support device or server downloads with source-provided library metadata. See [native extension worker and acquisition](NATIVE-EXTENSION-WORKER.md). This is a planning/qualification stage; the previously approved external-companion workflow below is retained as historical compatibility evidence, not the final product requirement.

## Install verified packages

In official packages, the server owner opens **Tools → Extensions**, enables the repository manager, and adds a trusted HTTPS catalog. Refresh older catalogs once to retrieve icon metadata. Check the source and signer before approving an install or update. No separate Java installation or environment setting is needed. Removing a catalog keeps installed packages. Uninstall removes the package.

Installation stores verified bytes only. See the restricted Browse profile below for the separately authorized runtime. If the packaged verifier is absent, altered, or cannot establish isolation, verification fails closed. Local builds without a qualified payload do not include the bundled verifier.

## Initial workflow (historical)

Use a separately installed Suwayomi-Server instance accessed by a narrow adapter. The operator reviews extension repository trust and manages extension installation, updates and source settings in Suwayomi. Manga Organizer keeps one authoritative download queue and import path. [Approved acquisition scope](IMPLEMENTATION-DECISIONS.md#owner-feature-selection)

1. Verify the companion version and capabilities. Search the operator's configured sources from Manga Organizer and retain source and chapter identity.
2. An owner selects a chapter and starts a manual download. Record it in the persistent queue and reconcile retries and unclear download acknowledgements against the companion and staging files.
3. Validate chapter coverage and files in staging. Present the verified import for review and preserve source and chapter provenance.

Organizer-managed companion packaging, extension lifecycle and source settings, scheduled acquisition, generating ComicInfo and rewriting downloaded covers, and Mihon backup import and progress interoperability are deferred. Catalog scans will offer read-only cover previews for association review. [Feature selection register](FEATURE-SELECTION.csv) · [Cover previews](CATALOG-ASSOCIATION.md#cover-previews-during-scans)

## Security and compatibility gates

Extensions are third-party executable code: opt-in only, isolate process/container, no Docker socket, no access to secrets or unrelated host files, restrict writable staging, validate network destinations, timeouts and resource limits, require explicit trust on signer/version changes, log provenance. Do not bypass access controls, paywalls or rate limits. Test with authorized or synthetic sources; no bundled extension list by default.

Verify the companion's actual API, authorization, extension trust and output locations for the selected version. The end-to-end fixture installs a synthetic trusted extension in Suwayomi, searches and downloads a fractional chapter through Manga Organizer, tests restart and retry, and verifies one reviewed import on Windows and Unraid. Include unsupported-version and credential-redaction checks. Apply the extension lifecycle, WebView, backup schema and distribution checks to the matching candidates when selected.

## Pass 4 compatibility evidence (2026-11-25)

See [pass 4](source-audit/PASS4.md) and [release comparison](source-audit/RELEASE-COMPARISON.csv). SW v2.4.2373 release commit and pinned branch diverge (146 ahead, 7 behind); both inspected ExtensionType files expose modern package fields. Inspected release mutations carry RequireAuth while branch adds explicit permissions and user-context changes; this does not establish the full release authorization model. Negotiate capability by authenticated schema/version, test extension store, install/update/uninstall/external upload, typed preferences, source search, queue enqueue/dequeue vs file removal and backup. Use a restricted integration account where supported. Older releases without verified granular permissions need separate isolation and explicit admin control, not silent fallback. MH v0.21.3 loader and audited pinned loader list library 1.4/1.6; release notes warn legacy support will be dropped later. Contract fixtures must distinguish actual versions and backup format; do not infer universal compatibility. Tag-source checks are not runtime tests.

## Pass 7 runtime distribution

Pinned SW source declares JVM target 21 while bundler uses Zulu JRE 25.0.5; do not equate compiler target with bundled runtime or assume stable parity. Its release dispatches a separate suwayomi-server-docker workflow: independently pin and audit that image repository and exact image digest. External separately installed companion preferred pending redistribution review; extension package and content rights separate. See [pass 7](source-audit/PASS7.md).

## Pass 20 verified Linux contract

Published Suwayomi `v2.4.2373` used the same server JAR in the tested Linux bundle and amd64 Docker image. The synthetic JAR installed, searched and downloaded a fractional chapter. The start mutation returned a GraphQL timeout on an empty queue in both artifacts, and on a populated queue in the standalone case even though the expected file was written. The adapter contract should evaluate GraphQL errors alongside queue and content state before recording success or retrying. APK/source-store flows, Mihon cross-version backup compatibility, and Windows and actual Unraid qualification are open. [Runtime evidence and fixture](source-audit/PASS20.md)

## Pass 22 companion and backup checks

The same Suwayomi release installed an external synthetic APK and downloaded its chapter on Docker. Hosted Windows passed the upstream MSI install and uninstall fixture. Published and pinned Mihon codecs decoded the generated backup in JVM tests. Store installation, additional package versions, Android device restore and actual Unraid qualification retain their own acceptance checks. [Pass 22 results](source-audit/PASS22.md)

## Native catalogs and owner opt-in

Open **Tools → Extensions → Enable manager** as the owner. No environment variable or restart is needed. **Disable manager** hides the catalog without removing trusted repositories or installed packages. The server stores the choice in SQLite. An explicit server configuration of `YOMIFOLD_NATIVE_REPOSITORIES_ENABLED=0` locks the setting off. A value of 1 supplies the initial default until the owner saves a preference.

Choose **Add repository**, supply the exact public HTTPS index URL, and inspect it. Check the displayed signer fingerprint independently before trusting it. The catalog supports JSON and embedded raw or gzip-compressed .pb files. Search runs across the full saved catalog before the 1,000-result display cap. This is repository management only. Stock Windows and Docker packages still lack a bundled verifier and runtime.

The protobuf reader follows the field numbers in [Mihon NetworkExtensionStore at 2c212212](https://github.com/mihonapp/mihon/blob/2c2122124d5d33981833919a424ca022a1afdfce/data/src/main/java/mihon/data/extension/model/NetworkExtensionStore.kt). It bounds input, expanded bytes and normalized catalog size separately at 16 MiB, checks integrity and limits counts, and keeps signed 64-bit source IDs exact. External protobuf lists and HTTP content encodings are unsupported. An unapproved external APK location in a protobuf listing is discarded and displayed as catalog only.

APK requests normally stay on the index origin. An HTTPS raw.githubusercontent.com index can also reference a github.com release APK from the same owner and repository on the default port. Only that release URL can return one 302 to the release-assets.githubusercontent.com production asset path. Both requests use separately validated public addresses and TLS under one deadline, with no proxy, cookies or automatic redirects. The temporary query is never saved to the catalog. Download limits, signer checks and manifest validation still apply.

Chromium on Windows and a non-root Linux Docker test instance inspected and added the public Keiyoushi index on 2026-12-26. The snapshot contained 1,777 entries and search found an entry beyond the first 1,000. Only metadata and a release HEAD request were used. Signed installation was tested separately against an isolated synthetic protobuf repository. This does not verify an end-to-end GitHub APK installation or real source execution.

### Catalog and installed icons

Refresh existing repositories once after upgrading to populate icon metadata. Tools → Extensions shows a package symbol while loading or if the repository has no usable icon. Removing a repository also removes its icon mapping. Icons identify the catalog listing visually and provide no evidence of signer identity.

The owner UI lazily requests images by package and repository ID. Inspection, catalog queries and ordinary library views do not download images. Modern JSON and protobuf resources can supply an HTTPS PNG on the index origin. For raw GitHub indexes, the server also accepts jsDelivr launcher PNGs under the same owner's matching `<repo>-source@main` tree in `src/<language>/<source>`, `lib-multisrc/<source>` or `core/src/main`. These requests expose the server IP and requested icon path to that host. The browser receives only locally served images.

The server rechecks the destination with the repository transport, rejects redirects, caps input at 256 KiB and 512 × 512 pixels, strips ancillary metadata and re-encodes to PNG up to 96 × 96. Three concurrent fetches share a 32-request admission limit. The 8 MiB memory cache expires successes after two hours and misses after two minutes. No APK download or runtime activation is required.

### Discovery contract and verification boundary

The internal discovery coordinator has no production registration, HTTP endpoint or APK transport. Run `dotnet run --project tests/publication_evidence` for the synthetic transport tests. This validates orchestration only. No source browsing is exposed in Tools until the worker is qualified.

* The future server adapter must supply a snapshot of explicitly enabled verified sources and recheck authorization at dispatch. Each source is keyed by package, normalized signer and exact decimal signed 64-bit source ID. A result's remote ID is opaque, case-sensitive and scoped to that source. Keep the first occurrence of each remote ID within a page. Do not combine different sources or infer identity from a title.
* Popular, Latest and source filters belong to one source at a time. A global search accepts up to 24 selected sources without sharing filters. It returns independent pages in completion order. Keep each source's pagination state separate. An unavailable or unsupported selection never invokes the transport.
* Share one coordinator across requests. Its three slots include timed-out work until the transport exits. The eight-second deadline includes queue time. A page holds at most 100 results. Require bounded wire decoding, cancellable asynchronous I/O, hard worker termination and independent OS isolation in the future transport. These limits alone do not sandbox a process.
* The local machine is x64. The existing ARM64 release jobs package the standard server and do not exercise the private verifier. The dedicated private verifier workflow separately exercises signed synthetic storage on native Linux ARM64, Linux x64 and Windows x64. The private verifier remains outside release builds pending matching JDK sources and license review, and OS-enforced data and network restrictions. See the worker design and PR #258.

### Reviewed series links

Migration 120 adds durable remote series identities for the existing catalog work model. One work can have many links. Each package, exact decimal source ID and case-sensitive remote ID reserves one association. The recorded signer must match on replay. A changed signer or different target requires review and cannot replace a link. A reviewed selection carries the installed package digest so a stale selection cannot be committed after an update. Retain the original package digest for provenance after updates or uninstall. Redirects follow the catalog's existing reviewed work redirects.

This internal persistence API operates inside the caller's review transaction. The future import UI must resolve authorized targets using the existing association workflow and revalidate the source and permissions at commit. It cannot treat a repository entry as permission to import. No HTTP write route is exposed. This stage neither creates series automatically nor changes metadata, local coverage, files or progress. A full catalog reset clears links. Normal library views do not query this table or contact extensions.

## Approved source browsing and existing-series review

The top-level Browse page lists a source only when the server supplies an explicit approval for the installed package, signer, APK SHA-256 and source ID. Only a qualified package can offer the isolated Pepper&Carrot profile. A built-in metadata adapter can provide browsing independently of APK execution. Repository declarations cannot grant approval. There is no environment switch for execution.

The owner can request Popular, Latest or Search for an approved source. All-source search is limited to 24 sources and three parallel requests. Results appear independently. No extension request is made during normal library reads. A result has a server-retained selection ID valid for up to ten minutes. Review searches local series and saved metadata in SQLite. The owner chooses an existing series explicitly. The server rechecks the installed revision and the target before linking. Conflicts roll back. This operation never merges metadata, downloads chapters or changes progress.

The signed worker test covers the store with two source IDs, including modified APK rejection. Browser tests separately exercise disabled production routes and use presentation fixtures for the enabled controls. A released APK runtime and chapter acquisition remain pending. A runtime registration requires independently qualified isolation, distribution, package-specific permission and an explicit owner opt-in.

## MangaDex metadata adapter

The owner can install the verified Keiyoushi MangaDex 1.6.8 or 1.6.9 package and explicitly use the built-in Yomifold adapter from Browse. Reviewed releases are 9b6656f-0 (106008) and c7833cf (106009). The repository signer, package name, SHA-256 and source IDs are pinned in MangaDexDiscovery. A different revision disables this adapter until separately reviewed. Changing the package cannot grant code execution. Existing links remain stored.

Popular, Latest and Search send bounded anonymous GET requests to the public MangaDex manga endpoint on owner action only. Latest orders by latest uploaded chapter. All languages, English and French have independent source identities. English and French filter by available translations. Only safe-rated metadata is requested and accepted. The discovery response may include the cover filename, publication status, year, original language and English summary. Validated cover references use the Library preview path and its provider policy. No account credentials, cookies or chapter pages are sent with browsing requests. A matching result can be linked to an existing canonical work after review. Results use MangaDex UUIDs. This does not establish page equivalence.

This adapter does not execute DEX. The [Keiyoushi source inspected](https://github.com/keiyoushi/extensions-source/blob/c7833cf159309b52be3d6bb47d23732fadf0403b/src/all/mangadex/src/eu/kanade/tachiyomi/extension/all/mangadex/MangaDex.kt) uses KeiSource, Android preferences, asynchronous client calls and serialization beyond the independently tested TachiyomiX subset. No third-party source implementation is copied.

## Reviewing a new series

From a result, review existing matches before choosing Add new series. The server uses the retained source title to create one manga metadata record and canonical work with a reviewed source link in a single SQLite transaction. No placeholder files or folders are created. A normalized title collision or a MangaDex UUID already attached through another language blocks new creation. Review and link to the intended work explicitly. This does not infer that different translations have interchangeable pages.

Library > Source series reads saved links from SQLite only when opened. It remains available to the owner if the repository manager is disabled or a package is removed. It is a metadata view and does not imply chapter availability.

## Linked chapter availability

Library > Source series > Chapters reads only SQLite. Refresh is an explicit owner action on one installed, verified source. A refresh replaces that link's cached metadata only after all requested pages validate. Other sources and local reading remain independent. The MangaDex adapter uses a bounded newest-first feed of up to 200 releases, excludes external readers and retains the original language, chapter UUID, revision, label and volume. It fetches no page images. A partial listing cannot establish that a chapter is unavailable.

Chapter labels are display text. Review chapter matches offers identified or explicitly declared canonical chapters within this work. A match records a single release as an alternative. The published catalog determines whether a local copy takes priority or the source is a gap candidate. The list does not establish new chapter identities or make remote releases readable. Use Change match > No match > Remove match to undo. Each review is scoped to the link, package digest and exact release metadata including revision. Changed releases require fresh review. Library progress, preferred copies and page correspondence remain independent. No page downloads occur.

## Reviewed page transfer qualification

The internal transfer path is not registered as a download endpoint. The generated acceptance test runs with the publication evidence suite or its `--metadata-adapter-probe` mode. No live requests are required. The metadata discovery broker keeps its original limits.

Only an exact reviewed gap can qualify. Recheck the installed digest and local catalog before and after transfer. Check the saved match and package between requests and compare the source chapter, parent, language, version and page count before and after acquisition. The host constructs the API requests. The shared transfer path requests sequential page slots and a revision check from a host-only session. It accepts no network destinations or filenames. A second generated in-memory provider verifies archive behavior independently of HTTP. The candidate MangaDex page plan accepts only https://uploads.mangadex.org with a constrained hash and distinct leaf names. Reject redirects, alternate hosts, unexpected MIME types, animated or invalid images and partial responses. Use one transfer slot, a three-minute deadline, 12-second request timeouts, up to 128 pages, 8 MiB per page, 12 million pixels per image and 64 MiB of total encoded page data. No caller path, untrusted archive entry name or temporary filesystem output is involved. Encoded byte digests establish retry identity only. They cannot transfer progress across layouts.

The generated test passes a complete CBZ to a temporary library root, runs normal scanning, reopens the store and reads it with BookReader alongside another transfer. It checks contention, cancellation, partial outage and retry. This does not qualify a live MangaDex origin, provider reporting requirements or a production write destination. Before activation, qualify an authorized provider fixture and the provider's current transfer rules, add durable owner requests and recovery, and revalidate an approved intake destination with no-overwrite, duplicate and provenance checks. Keep incomplete or unreviewed data out of published roots.


## Browse and Library

Use Tools > Extensions to manage repositories and packages. Browse (/browse) reads installed source options from the owner-only /api/extensions/sources endpoint. No remote discovery starts until the owner uses Popular, Latest or Search. All extensions groups results by eligible source, with at most three simultaneous requests and a limit of 24 sources per action. Choose a single source for pagination or supported search filters. The built-in adapter accepts an allowlisted publication status only on search. Changing source clears that filter.

Open a result to review the source identity, artwork and metadata. Add to library lets the owner include the retained source synopsis and status on a new work. Link to existing series attaches another source without writing existing metadata. Neither action creates files or changes progress. Local Library browsing never loads this discovery page.


## Isolated Popular on packaged servers

In Tools → Extensions enable the manager and review the repository and signer.
Install verified Pepper&Carrot 1.6.2. In Browse select the source, review the two
public hosts and check the isolation consent box, then choose Popular. Changing
the selector or reopening Browse clears consent. Only the reviewed English Popular
item and French filtered item are exposed. This version has no Latest or text
search. A failure fetching either host, an updated APK, an altered runtime, a
root Linux process or an unqualified build does not fall back to unrestricted
execution. Recheck the installed version and connectivity before retrying.

Keep Library database-backed. The next UI milestone shares actual Library
catalog and detail components, groups packages with separate languages and
distinct source identities, and reuses Import's metadata editor and automatic
matching with one Link to library action and manual magnifying-glass search.
Support multiple reviewed source links without overwriting metadata or progress.
Direct Browse reading without a Library link, separate release-specific progress
and subsequent server downloads remain future work for this profile.

### Browse interaction decisions after #295

Reuse Library's actual catalog shell, controls, cover settings, cards, rows, pagination,
loading and empty states and series detail presentation. Keep remote requests and local
availability separate. Group Extension by signed installed package and revision. Select
distinct sources separately and offer Language when applicable. Use a genuine aggregate
once or fan out to individual languages. Preserve source IDs, language, revision and
signer in every request, result, error, cache and association.

One **Link to library** action supersedes separate add and link actions. Reuse Import's
automatic association and confidence rules, magnifying-glass provider and existing-series
search, editable source-prefilled metadata and review. Require explicit resolution of
ambiguity and new works. No title-only merging. Allow multiple links, including distinct
sources in one package. Keep reviewed metadata unless explicitly changed and preserve
edition, language, release mappings and local positions.

Future reader milestone after qualified browsing: open an authorized release directly
from Browse via shared chapter list and reader with no metadata review, link, canonical
work or file import. Key transient progress by source and exact release. Only associate
later by explicit review with verified page correspondence. Never infer page equivalence
from numbering. This is a plan, not a released capability.

### Direct reading from Browse

On the qualified Pepper&Carrot 1.6.2 revision, choose Popular, open the English or French result and select **Load chapters**. Read is independent of Link to library. Only explicitly open chapters returned by the installed APK are eligible. The reader uses the shared chapter list frame, paged canvas and navigation. It keeps a temporary position in the current detail view only. Closing details discards that position. It never creates a work, file, association or progress record. Linking later does not copy page numbers.

The owner authorizes each load. The original six-response Popular budget stays at 208 KiB. An index gets one additional 80 KiB HTML slot (observed about 69–72 kB) and a selected episode one 64 KiB HTML slot (episode one about 54 kB). Both sides enforce the language and path grammar. The server accepts only the matching episode's low-resolution JPEGs on the pinned public HTTPS origin, with the existing no-redirect transport and full raster validation. No audio, arbitrary links or third-party image URLs. One load runs at a time, with a 90 second deadline, 128 pages, 8 MiB and 12 megapixels per page, 64 MiB per chapter. A failed load publishes no pages. One completed chapter is available in memory for up to one hour or until replaced, disabled, uninstalled or restarted. Reopen from Popular if the selection expires. Server downloads are separate.

Content credit: [Pepper&Carrot by David Revoy](https://www.peppercarrot.com/), [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). The package does not include comic pages.

### Reviewed works in Library

The owner's normal Library series query includes reviewed source works before sorting, filtering and pagination. They are independent of folders and appear alongside the selected folder. A confirmed published local copy takes precedence across the server, identified by work aliases and reviewed file associations, never a title match. The all-zero root in the owner series request is a query scope for an installation without a local folder. No root or file is created. Source-only rows are excluded from file operations and reading summaries. Metadata and link details remain available from SQLite when repositories are disabled. Opening details does not refresh any provider.

Browse uses the Library page preference. A provider batch can be smaller than the displayed page. Accumulate in order by exact source and remote identifier, keeping the tail across page boundaries. Fetch at most 20 batches per selected-source action, four per source for federated discovery, with three concurrent source loaders. Retry the same batch on failure. Older pages replay from the corresponding provider batch and live catalog changes can alter ordering. The temporary MangaDex adapter still uses three items per network request to respect metadata limits. It must be retired only after the signed APK itself passes parity checks with preserved source identities, links, layouts and progress.

### Library performance qualification

For changes to the series list, benchmark synthetic large local-only and mixed libraries with cold and warm caches.
Measure SQLite query counts and plans, API time, first visible cards, responsive list rendering and artwork request counts
on desktop and mobile. Check for repeated full-list fetches, per-row queries, unindexed joins or sorts, pagination and
thumbnail fan-out. Trace Import and Link candidate search where they share these paths. Compare before and after with the
same data, sort, filter and page, verifying reading positions and offline operation. Library first render must make no
live source calls. Defer nonessential artwork and details. Never use a private library for these benchmarks.

#### Synthetic scan baseline

Measured on Linux x64 under WSL with a Windows-mounted database. Treat the timings as local observations.
Start a fresh server and owner account, stop it, seed a single published root, then restart. Use deterministic
titles Book 00000 through Book 04999, unique series keys, five unique content records with matching metadata and
bindings per local title. Every tenth work is remote-only and every tenth starting at index five has both a local
and a remote source. Keep source requests disabled. This isolates catalog queries from image transfer.

Measure the first Library navigation at 1440px and repeat at 390px, recording the series response separately from
the first visible card. Request title order, 50 rows, linked works enabled, then repeat twice, change offset to 50,
search for Book 0001 and reverse title order. Compare the initial titles, counts and page boundaries. Run published
association search with the same text and a 20-row limit. Repeat with 2,000 local titles and null inferred file titles.
Use tests/cover_reading_batch.py on both builds for independent progress and metadata parity with generated CBZs.

| 5,000 mixed titles, milliseconds | Before (6bb4aa7) | Candidate |
| --- | ---: | ---: |
| First desktop series request | 2718 | 779 |
| Two warm requests | 2708, 2687 | 790, 729 |
| Second page | 2722 | 717 |
| Search | 2631 | 730 |
| Reverse title order | 2710 | 762 |
| Mobile series request | 2630 | 734 |
| Published association search | 2735, 2692 | 996, 965 |

The exact count and page share one materialized Library query. Published association search now uses one query
for count and page and one for all returned locations, previously two plus one per match. These counts exclude
connection setup and cache pragmas. The 16 MiB SQLite target is per active unpooled scan connection and allocated
on demand. Retest memory under concurrent readers, image-heavy pages and native Windows storage before generalizing.

#### Indexed pagination experiment on 4e2825c

Development measurements only. The production schema and routing remain unchanged. The existing query
scans files, checks scoped bindings, groups by series, then uses temporary B-trees for distinct counts
and cohort ordering. It materializes published members and filtered rows before LIMIT.

Use the mixed fixture above at 5,000 and 20,000 titles, one owner-visible root, no artwork or reading
overlay. In a disposable database materialize folder_series from the unfiltered Library SeriesQuery with
sources enabled, the root ID bound and no series key. Keep root_id, series_key, title, file_count,
suggested, has_cover, has_metadata, cover_key and work_key. Index root_id and series_key uniquely.
Add two indexes on title COLLATE NOCASE (ascending and descending), each followed by series_key and
root_id ascending. Commit and restart. Left join the exact count to an ordered 50-row page and look up
cover revisions for that page. EXPLAIN QUERY PLAN confirmed both title indexes. The synthetic title
search used title_contains on title alone, so it cannot substitute for full alias and path search.

| Milliseconds unless noted | 5,000 | 20,000 |
| --- | ---: | ---: |
| Warm API before | 716–733 | 8381 |
| Projection build | 773 | 8125 |
| First API after restart | 103 | 142 |
| Warm API after | 63–64 | 102–106 |
| SQL through row extraction | 17–18 | 61–62 |
| Offset 50 / descending | 61 / 64 | 100 / 106 |
| Title search | 100 | 237 |
| Import candidate lookup, unchanged | 981–1050 | 10660–10690 |
| First visible card desktop / mobile | 741 / 656 | 2458 / 2208 |
| Database growth in bytes | 2646016 | 10493952 |
| Restarted process peak RSS in KiB | 177048 | 205600 |
| 100 title edits before / after | 1.024 / 2.268 | 0.998 / 2.155 |

Linux x64 under WSL, Windows-mounted storage, Chromium at 1440 and 390 pixels. API overhead includes
routing, connection setup, serialization and loopback. Browser JSON decoding rounded to zero ms.
Edits are medians over 11 rolled-back Windows SQLite transactions excluding commit and recomputation.
The first page at 20,000 matched baseline JSON. First desktop card fell from 11,384 to 2,458 ms.
The roots request alone took about 2.1 seconds. Peak RSS includes the whole process and Link query.

Before adoption, key by visibility scope, root and canonical work and retain aliases and membership.
Transactionally mark old and new groups dirty on imports, edits, moves, deletions, binding and review
changes, redirects, cover selection, links and relevant refreshes. Invalidate whole affected scopes
on folder-role changes. Persist generations and dirty keys. Read the generation, totals, page and
reader overlays in one snapshot. Fall back to the existing query on stale or unsupported scopes.
Publish bounded rebuilds only at the same generation. Recheck on restart. Keep progress and chapter
availability reader-specific. Compare every filter, sort, alias, page boundary, cover choice and reader
state across concurrent writes, interrupted rebuilds and upgrades before enabling the projection.

#### Local lookup follow-up

On the same 20,000-title shape, the Import candidate API at /api/file-associations/series returned
the same nine matches in 1,295 and 1,224 ms after restricting visibility probes to matching IDs.
Exact provider lookup uses the existing unique provider/external ID index. The root list took
16–40 ms with no stored preferences, because it could skip the per-file preferred-cover lookup.
This does not establish performance with populated artwork. Without the experimental projection
the main series API still took 8,271 ms and the first desktop card appeared at 8,378 ms.

Browse uses /api/extensions/review instead. In the #304 Linux candidate, a real signed Pepper&Carrot
Popular selection with a generated 20,000-title library returned ten matches in 1,083 and 1,049 ms
for manual search and 2,207 ms with automatic matching enabled. These were local database calls
after browsing. Neither lookup needs a live metadata provider to confirm an existing local result.

### Linked chapter intake

An installed source ticket from Library must remain tied to the same
canonical work, source, remote ID, signer and package revision. Validate
the association again before returning the chapter. Keep this grant
separate from a Browse selection. Library intake requires a reviewed
destination and an exact release association. Direct reading alone
must never initiate import or create local files.

The signed Pepper&Carrot owner regression opens the linked English first
episode after reviewing English and French against one work. The temporary
intake test passes only the six authorized page images and opaque identity
values to the test process. It verifies the deterministic CBZ, source and
CC BY 4.0 credit, two normal scans, restart and byte-identical ordered
BookReader pages. Its session-scoped test grant is not a canonical
chapter assignment. No server download endpoint is enabled.

Before publishing local files, support reviewed non-GUID episode snapshots
and bind their exact revision to a canonical chapter. Require a durable
owner request, reviewed intake root, collision-safe publication, alias and
progress preservation, recovery and duplicate checks. The existing
MangaDex snapshot path requires GUIDs and cannot supply these grants.

Manual regression on Linux x64 with Chromium at 1440 and 390 pixels:
install the approved package, select English in Browse, consent to Popular
and review Link to library. Open the saved work via the ordinary Library
series link, choose Load chapters, then read The Potion of Flight. Advance
to page two, return to chapters and resume. Both widths opened the same
series route and resumed on page two. The test opened 39 chapter rows and
six episode pages. Catalog size is not a fixed acceptance condition.

### Linked episode snapshots and Import folder consent

Only an explicit owner action on an opened linked episode saves a
partial review snapshot. Keep the original language key and episode
path. Use a version 8 GUID derived from the signed source identity,
path and ordered JPEG digest for the release. This is an exact-byte
revision identifier, never a cross-release reading position mapping.
Reopening the same bytes is idempotent. Changed bytes need fresh review.
Keep the canonical chapter match separate from folder consent.

Approval selects a configured managed Import-only folder for this exact linked
release. Bind the owner, canonical work, signer, package revision, source,
language, layout and reviewed folder path. No free-form paths, automatic
folder creation or automatic approval. Revoke stale decisions and check
for collisions. This milestone stores decisions only. A future publisher
must recheck consent, current chapter match, local absence, approved
filesystem identity and no-replace semantics before any file write.

Folder approval now includes the observed directory identity (device and inode
on Linux, volume and file index on Windows, plus creation time where available).
Older path-only approvals require explicit renewal. An unavailable identity or
replacement directory cannot use the old key. Observation alone cannot prevent
an ancestor swap between validation and a write.

The isolated intake rehearsal persists an intent before a no-overwrite rename,
then reopens it after simulated loss of the completion acknowledgement. It checks
the exact transfer key, decision, physical file, directory and archive digest.
A generated fixture exercises managed Import scanning and a simulated reviewed
handoff. The signed episode fixture checks attribution and identical reader pages.
These tests use private temporary paths. The foreground Import flow below
combines handle-relative staging, durable owner approval and the reviewed
chapter handoff. Generic page providers have no publication authority.

### Linux descriptor-relative publication qualification

The generated and signed intake tests also exercise a Linux-only primitive in
disposable folders. It checks the pinned directory descriptor against the
reviewed identity, writes an unnamed O_TMPFILE, verifies the flushed bytes,
then checks the decision callback, cancellation and identity again before
linkat publishes a single release-GUID filename with no overwrite. A directory
fsync failure after linking is an uncertain result requiring reconciliation.
Unsupported filesystems and missing procfs must fail closed without a named
temporary-file fallback. The Windows-mounted WSL checkout returned errno 95.

The internal publication primitive is called only by qualification tests. Its caller must
record the open staging file identity before linking and recheck authorization at commit.
Tests persist a receipt, reject a byte-identical replacement and reopen the original
file through the normal scanner. Transactionally rechecking owner decisions and
canonical matches, durable reconciliation and the reviewed Import operation remain
prerequisites for activation.

### Reviewed source artwork

In Browse → Link to library, a new series with eligible artwork offers to save its cover by default. Uncheck the box to skip it. The choice applies to this one image only. It does not enable automatic metadata or replace a cover when attaching to an existing series. To fill a missing remote-only cover, open the saved source's Chapters, request missing artwork and refresh. Older clients that omit the choice retain the provider's automatic setting.

The owner submits a retained selection or a saved link, never an image URL. Host-registered policies bind the signed package revision and source to an approved artwork provider and validate the remote work and path. The bounded provider service decodes the image and the normal Library stores the cover and thumbnail. Missing artwork is optional. Local files and saved choices take precedence, and Library reads never initiate backfill. Only the previously supported MangaDex discovery revisions have a production image policy. Read-only stock search grants confer no artwork permission. Generated multi-source fixtures exercise independent permissions, retry on explicit refresh and offline persistence.

During new-series review, retained title, synopsis, status and saved artwork carry the source name, selected language, signed source identity, revision and remote work reference. The server compares reviewed fields with the retained result. Modified values remain manual. Attaching another source leaves these origins unchanged. This attribution grants no automatic search, refresh or execution rights.

### Manual metadata providers for saved works

Open a saved series in Library and choose **Find metadata**. Eligible installed packages appear once in the metadata provider selector. Choose a source or language and search explicitly. The server returns supported options to the owner from the current installed inventory. Opening Library, combined provider searches and automatic refresh never invoke extension searches. Restricted read-only stock grants remain separate from reviewable metadata providers.

Review a result and confirm the link to keep existing artwork, progress and fields unchanged. For an existing link, choose **Review linked metadata** to compare synopsis and status in the shared field table. Current values are selected initially. The server requires the exact signed source, package revision, retained result, canonical link and unchanged saved metadata. It rejects expired, ambiguous or stale choices. Only the selected values and their origins are updated. Unassigned intake groups still require the ordinary Import association step before using this saved-work picker.

Run `python tests/extension_metadata_review.py PATH_TO_SERVER_EXECUTABLE` with a built WebUI and Playwright Chromium to exercise the picker at desktop and phone widths on disposable generated data. This test intercepts source and association responses. The separate `--generated-artwork-review` evidence test exercises the real store with signed fixture inventory, generated provider data and a loopback image.

### Reconciliation before Import review

The internal archive receipt verifier needs a trusted receipt, the current transfer
grant, the current destination decision and an authorization recheck. It derives
the leaf name from the release GUID. It checks the directory identity, single-link
file identity and bounded length, hashes through the checked handle in 64 KiB
blocks, then rechecks authorization and the named file. It needs no original
archive in memory and performs no network requests.

Verification is evidence for review at that instant only. Never read receipts
from the intake directory or accept them from clients. A missing or mismatched
file must not be adopted, deleted or republished automatically. The internal SQLite journal records a staged receipt before publication. It
binds the decision, owner, managed intake root, path fingerprint, current
package and reviewed release. The receipt is capped at 64 KiB. Recording
uses full SQLite synchronization and rechecks the indexed transfer scope
inside the transaction. Reads and hashing do not hold a writer lock.

Only an identical retry can reuse this record. Revocation blocks recovery
but leaves evidence intact. A subsequent decision cannot silently replace
a prior intent for the same owner and release. The journal is separate from
ordinary Library reads. Generated fixtures seed consent, reload the record
and verify scanner readback. The real episode transfer gate stays closed.
After scanner refresh, the internal handoff requires explicit review of the
file ID, content ID and exact canonical chapter, including edition and volume.
Recovery verifies the file outside the write transaction. Inside it, the
server checks the approval again, checks the scanner row and content digest,
rejects local coverage and stores the journal claim and ordinary Import
chapter draft together. A manual draft wins. A conflict rolls back both
changes, and replay cannot recreate a cleared draft.

This transaction only stages chapter coverage. It neither schedules transfers
nor authorizes a move from Import to Library. Confirm the canonical series
and final placement in Import.

### Windows pinned publication qualification

The x64 publication code holds the reviewed Windows directory without delete sharing and rejects final reparse points. It opens one exclusive, randomly named staging file relative to the handle with create-only and delete-on-close semantics. After flushing and checking the digest it repeats authorization, cancellation, path and directory identity checks. It links a single generated release filename relative to the same directory handle without replacing an existing entry. Closing the staging handle removes the temporary name. Failure to support these operations fails closed. No path-based fallback is permitted.

Use the publication evidence runner with `--windows-intake` for a generated multi-buffer test. The signed intake and synthetic archive regressions also exercise this primitive on Windows. These checks cover stale identity, digest failure, revoked consent, cancellation, attempted destination movement, collision and final byte identity. They do not prove power-loss durability, network filesystem support or reviewed Import reconciliation. Only the explicitly confirmed foreground Import flow below can publish a linked episode.

### Revoke a saved episode destination offline

In Library, open Source series, expand the linked work and open Chapters or Saved
episodes. The owner can revoke a recorded destination approval beside the saved
release, including after the source becomes unavailable. This reads the local
chapter snapshot only when expanded. It does not check the folder, contact the
provider, authorize a replacement, schedule a download or affect existing files.

The server checks the authenticated owner and CSRF token. A single conditional
delete checks the canonical work (including redirects), package, source, remote
language key, release and exact decision. A stale tab cannot delete a newer
decision. Reopen the saved list after a conflict. A new approval still requires
the normal reader review. Publishing a file and staging its coverage each require a separate confirmation.

### Saved transfer reviews

In Library → Source series, expand a linked series and open its saved chapters.
After approving an Import destination in the linked reader and matching the
saved episode to a missing canonical chapter, use **Review transfer**. Check
the episode, language, chapter, edition, filename and approved folder, then
choose **Save for transfer review**. The queue filter finds these series
after a restart. It reads local metadata even if the provider is offline.

Only the owner can inspect, save or remove a review. Each confirmation binds
the saved package revision, signer, source, language, release layout, chapter
mapping and destination decision. The queue holds up to 100 reviews per owner.
A repeated confirmation reuses the same ticket. Removing a ticket keeps the
destination approval. Revoking or replacing that approval removes the ticket.
Changes to a match require a fresh review. An existing archive intent blocks
a new review for that release.

This queue schedules owner review only. It neither performs nor authorizes
a future unattended transfer. No page fetching, folder probes or file writes
run on startup. Final transfer consent, qualified page acquisition, fresh
directory checks and reviewed file placement remain separate requirements.

### Save a linked episode to Import

The internal dispatcher accepts an exact review ticket and a current linked
reader session. It does not request fresh pages, credentials or URLs. It
rebuilds the release identity from ordered page hashes and verifies the
installed revision, language, chapter target, approval, root and ticket.
It uses the bounded transfer and no-replace publication path. An isolated
receipt retains its ticket and review fingerprint. Recovery and draft
staging require the same current approval, package and chapter match.
After a restart a new transfer needs a new reader session. An existing
receipt can be verified without that session.

The offline qualification target replaces the server entry point only in
the test executable. It verifies the pinned signed APK and supplies generated
HTTP response bodies to the packaged isolated reader, including generated
JPEGs. It exercises interrupted acquisition,
queue withdrawal, publication, separate-process recovery, scanner ingestion,
manual draft rollback, reviewed staging and reader byte equality. It does
not prove live provider availability. The extension itself executes in isolation.
The standalone fixture uses English and the browser fixture uses French.

Only current, linked Pepper&Carrot 1.6.2 sessions on the two pinned signed
revisions qualify. The worker uses an English catalog baseline independent of
the host locale. English and French reading remain explicit. The owner must
open the episode through the linked reader, save its snapshot, approve a
managed Import folder, and match a missing canonical chapter. Then open Library → Source series → Chapters,
save the review and reopen it. Check the signed revision, source, target and
Import destination. **Save CBZ to Import and scan folder** consumes a single-use
two-minute owner confirmation. It cannot run on startup. After scanning,
reopen the review and choose **Stage Import draft** to submit chapter coverage
for the exact scanned file. **Review staged draft in Import** opens the usual
intake view. The scanner assigns a provisional intake key. Association and
final placement in the Library still require normal review.

The durable preparation gets a nonce. The owner can discard a preparation
that never reached the placement boundary. Before placement the publisher
must durably clear that nonce by compare-and-swap. The final directory-relative
link and current authorization check share the SQLite writer lock with
revocation. Cancellation before placement leaves no published file. Once a
link could have succeeded, retain its receipt even on disconnect. Recover
only the identical verified file. Missing or conflicting evidence after this
boundary needs manual investigation and never triggers automatic republication.

For local browser qualification build the client, publish the server with
the qualified PrivateApkVerifierDir and CustomAfterMicrosoftCommonTargets set
to the absolute path of tests/episode_dispatch/Web.targets. Run
`python tests/episode_dispatch/web.py <fixture-apphost> <pinned-apk>` with
Playwright and Chromium available. Never distribute that test build.

### Reading a matched source release

In Library, open the linked source's saved chapters and review chapter matches.
An exact match from an installed isolated reader can offer **Read this release**.
This explicit action runs the signed source, validates its current chapter and
page list and compares the ordered page hashes with the reviewed layout before
opening the shared reader. A changed layout needs fresh review. Reading never
approves an Import destination, moves local progress or replaces a local copy.
The normal local reader remains the default.

MangaDex factory registration currently accepts only the search operation.
Its search grant and response broker cannot authorize a chapter feed, page
manifest or image host. Those operations need independent, source-bound
request and response validation before the same reader route can offer them.

### Installed APK Browse dispatch

Browse must resolve one server-owned operation plan from the exact verified installation,
source and language. Use the same plan for capability display and command admission.
Package names, manifest claims and client-supplied filters cannot grant execution.
Keep separate broker policies for independently qualified request and response formats.
An aggregate language option must not hide distinct sources or transfer permission
between them. Explicitly show unavailable operations. New APKs require qualified
worker contracts before introduction. The goal is shared Mihon catalogue operations
with bounded source-defined filters, not additional site adapters.

The first shared dispatch step covers the existing signed single-catalog and factory
profiles. Both go through the same Browse option, validation and isolated dispatch
path. The former offers one Popular page with English/French results. The latter
retains owner-approved English safe-rated ongoing search for at most two pages.
The filter schema exposes qualified choices only. A locked grant is never an editable
filter. No new host, APK, operation or permission is admitted by this change.

Remaining compatibility boundary: FactoryLoader pins one DEX digest, conversion
inventory and factory entry point. FactorySearch restricts source IDs. BrokerSearch
checks a specific request shape and filter layout. StockProbe uses a different
single-catalog command and response format. A common CatalogueSource invocation
and validated filter projection across these two entry-point types must preserve
exact artifact and API inventories, origin policies and response limits. Generated
responses in the desktop/mobile test prove offline dispatch only.

### Shared CatalogueSource invocation

After independent signed-code admission and source selection, both direct and
SourceFactory entry points must call the same bounded JVM catalogue implementation.
Only host code may choose an operation. Use the selected source's actual filter
objects and page order. Validate page shape and unique remote identities before
the existing profile-specific response checks. Preserve the single-source
suspended completion requirement and dispatch budget. Do not infer network
permission from supported methods, filter labels or returned URLs.

Windows x64 offline qualification used packaged signed Pepper&Carrot 1.6.2
and MangaDex 1.6.9 with generated responses. Chrome exercised source switching
at 1440 and 390 pixels. A separate confined factory qualification ran Popular,
Latest and two filtered search pages for each of English and French. These extra
operations are test-only. CatalogueCall shares JVM calls and result checks,
but DEX admission, factory discovery, filter encodings and broker policy still
require reviewed profiles. No additional package or live capability is enabled.

### Offline catalogue profiles

A profile binds an exact signed artifact and DEX inventory to a reviewed entry point,
operation limits and broker scope. Discover either a direct CatalogueSource or a
SourceFactory under isolation. Match every discovered source and filter schema again
on use. A source can narrow its declared capabilities but cannot grant itself network
access. Support bounded native checkbox, select and three-state filters. Reject
ambiguous filter keys, changed values and unsupported types. Fixture authority is
limited to the generated test build and its temporary data directory.

The Windows x64 test uses two independently signed, locally compiled APKs. Valley is a
direct source with a checkbox and no Latest. Harbor is a two-language factory with
a select and a three-state filter. Both use the same loader and invocation contract.
Their responses come from the APKs without HTTP. The test calls the ordinary owner
Browse route at 1440 and 390 pixels and asserts exact source IDs, ordered results
and requests for both provider pages. These are short batches combined by the
existing Library paginator. The initial discovery test seeded verified installations. The installation-bound
test below supersedes that setup without enabling a new live source.

For reproduction see the signed offline catalogue and Browse steps in
`.github/workflows/private-verifier.yml`. Build Android fixtures using JDK 21,
Android 36 and build-tools 36.0.0. Only the APKs and public digest records cross
jobs. The offline loader and generated pin class go into a separate test copy of
the verified worker. Release inventory checks reject either class. Production
still needs a reviewed installer binding the entry point and inventories to
a verified revision, explicit pre-discovery consent, a scoped network policy
and independent platform qualification. Grouped, text and sort filters are
unsupported by this contract and must not be silently flattened.

### Installation-bound offline discovery

Installation verifies and stores bytes. Only an independently reviewed host profile can
offer an owner the separate option to discover sources. Bind consent to the owner,
installation timestamp, signer, package, artifact, declared source list and profile
revision. Match the complete discovered source list before storing a schema.
Discovery and browsing have no network grant. Revoke on replacement, removal or
manager disable. A restart may read an active schema without executing the package.
Only the isolated qualification build registers the generated APK profiles.

Qualification on Windows x64 uses Tools → Extensions to enable the manager,
inspect and trust each generated repository, verify and install both signed APKs,
then review discovery on the Installed tab. Only the repository HTTP responses
and reviewed test profile registrations are supplied by the fixture build.
The ordinary owner endpoint checks anti-forgery and a revision-bound review token.
Each discovery decision rotates the Browse grant. The test cancels, approves,
revokes and reapproves through the UI, restarts the process before desktop/mobile
Browse, denies stale grants, and restarts again to verify revocation.

The release contains the consent store and UI but no additional reviewed
offline profiles. Adding a repository cannot register one. This does not grant
network permission, direct reading, artwork access, linking or metadata writes.
Existing qualified stock behavior is unchanged.

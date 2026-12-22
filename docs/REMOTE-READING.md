# Remote reading and device sync

The owner requires one primary server for the main library and its reading progress. The primary can run on Windows or on a qualified Linux deployment, including Unraid/Docker. Android, Windows and Linux devices connect as clients. Optional subscriptions let a client browse and read libraries on additional servers. [Approved baseline](IMPLEMENTATION-DECISIONS.md)

The server stores each reader's Library card status and chapter or volume totals as a derived SQLite summary for that folder and series. Affected summaries are invalidated in the same transaction as changes to reading marks, file coverage, publication metadata or work identities. The next Library request calculates missing summaries from the existing progress and catalog records. The series list and reading-status filters reuse valid summaries across requests and server restarts.

## Server and client responsibilities

- The primary serves the main library from its configured storage. It owns the canonical catalog and validates reading-progress updates for that library. Reading on the server machine uses the same client and server contract as remote reading.
- The WebUI reader uses one owner account. The owner can open the same chapter on Android, Windows and Linux and resume at the position saved by another device. The reader offers right-to-left paging and continuous vertical scrolling for webtoons. Household accounts, managed offline reading and third-party progress sync are deferred.
- Each server subscription has its own endpoint, credentials and library namespace. Switching servers selects a different library. The client keeps cached item IDs and any progress for that context separate, even when servers use the same title, account name or chapter ID. The selected primary remains the authority for the main library. Progress synchronization for subscribed libraries is deferred pending a separate policy.
- Use authenticated API access for remote reading. Library access and progress updates are scoped to the account, and each connection uses credentials issued by its server. A server subscription grants access only to what that server exposes to the account.

## Reader formats

Yomifold Android has a built-in reader connection under **Settings → Yomi Server**. Enter the LAN address and owner password, then choose **Browse server library**. Bare addresses use port 8787. An HTTPS URL can be used for remote access. The app saves connection settings encrypted with the Android Keystore. [Yomifold Android repository](https://github.com/desapoint/yomifold-android)

Use the source’s search to find a series by title or alternate title. **Latest** sorts series by when their newest file was added to the published Library. Adding a chapter or volume brings its series back to the top. Scanning files in Intake leaves that order unchanged.

The authenticated `/api/yomi/v1` catalog lists published Library series and serves their archive pages through the same image validation and conversion as the WebUI. Mihon models reading units as chapters with an ordered page list. The default mobile catalog publishes each volume as a full archive until chapter ranges account for its readable pages. Complete volumes appear as ordered chapters. The server checks indexed chapter folders, reviewed page ranges, and the saved Default release layout, including edits from Simple and Advanced mapping. A chapter that crosses archives is listed when the affected archives have complete coverage. Explicit release exports and reader preferences retain their chosen layout sequence. Labels show the volume first when known, followed by the chapter number and its title when available. A full archive label shows chapter coverage from reviewed assignments or verified pages, such as **Volume 2 · Chapters 6–8, 10**, even when the page mapping is incomplete. Mihon uses the separate chapter number to detect gaps, so it may still report chapters inside an unnumbered volume entry as missing. Previously issued URLs remain readable while their verified pages and sources are still available. The native reader saves chapter status and resume positions on the device. Android never writes reading progress to the server or sends it to trackers.

Opening the Web reader from a catalog page keeps that page beneath the reader. Closing it or using the browser’s Back button restores the source page, including the active search, expanded rows, and scroll position.

The catalog serves the same selected series cover as the Library. Cover URLs change when the artwork changes so a source refresh can replace cached images in Android. Series details include the description and author and artist credits. Manual credits in Edit metadata take precedence over matching provider roles.

Cover responses can be cached privately. When a client requests a cached URL again, it revalidates the image's ETag with the server. An unchanged cover returns HTTP 304 without image bytes. A changed cover is sent with a new ETag.

The web reader and Android page API open the archive index and read image headers for page order and layout. The server decompresses, validates and sends individual pages when requested. A spread can begin displaying while its other page loads. When the filesystem can confirm the same file version as the library scan, reader startup reuses that verification. For older entries and storage without reliable change stamps, opening verifies the full file with SHA-256. For large files the reader can overlap the next read with hashing the current block. Later page requests validate against the archive's page checksums when available. When a PDF page needs full verification and rendering in the same request, the renderer uses the same bytes checked by SHA-256.

For an indexed ZIP or CBZ, the Web reader can request its initial image with the manifest. The server reads the image on the verified file handle and sends it only when that image matches the resolved first or resume page. The initial image is bounded to 256 KiB. Other pages and opens that need a different source use the existing page requests.

Solid RAR manifests can collect page dimensions in one forward archive pass. The reader still applies the same natural page order and cover rules.

Both readers share the server's two-minute cache of validated pages, including JPEG conversions. The server checks the archive location before serving a page and bounds the cache to 64 MiB.

The solid RAR reader can reuse a forward decode for up to seven upcoming entries and 8 MiB of additional decoded data. These pages share the existing image cache. On storage without a trusted change stamp, early reads and uncached jumps to the final page use the individual checksum path when a checksum is available. The server checks the full archive hash before filling or reusing a batch. If the hash differs, an individual page can still be read through the existing checksum check.

The web reader reuses resolved page orders for mapped chapters, reviewed archives, and saved release layouts. Each page request checks current Library access and mapping state before reusing a window. Outdated mappings prompt the reader to reload the current page order.

| Format | Included releases |
|---|---|
| CBZ / ZIP | Unencrypted image archives |
| CBR / RAR | Unencrypted single-volume RAR4 and RAR5 archives, including solid archives |
| CB7 / 7z | Unencrypted single-volume archives using Copy, LZMA, or LZMA2, including solid archives |
| PDF | Unencrypted documents up to 128 MiB, rendered as JPEG pages in document order |
| EPUB | Image-backed fixed-layout books with one raster image per spine entry, either directly or wrapped in XHTML or SVG |
| Loose images | Subfolders with two or more supported raster images and no archives at the same level |

The reader keeps PDF document order and EPUB spine order. Loose image folders use the same natural filename order and cover rules as comic archives. Each folder has a content ID based on the names and bytes of its pages. The scanner keeps the images in place. Managed file transfer, deletion, and quarantine apply to individual archive files.

JPEG XL pages | Open a chapter through the WebUI, read in page order and resume from a second client. |
| Next formats | More RAR variants and loose image folders | Verify solid and split RAR variants and folder page order. Use the same reading and progress contract as CBZ and ZIP. |
| Later formats | CB7/7z, PDF and fixed-layout EPUB | Qualify each decoder on Windows and Docker and verify that its page anchors survive ordinary client handoffs. |

JPEG XL pages are served as JPEG and JPEG XL covers are cached as JPEG. The server retains the original archive. The conversion uses the pixel format reported by the decoder to preserve colors and image width on Windows and Linux. Quick scan regenerates cached JPEG previews from the previous encoder. The reader shows the recognized archive cover as page 1 and counts it once. A readable ComicInfo `FrontCover` takes precedence. Otherwise, filenames such as `0.png`, `00.png`, `000.png`, `cover.png`, and `front-cover.png` can identify the cover. The rest of the pages retain natural order. ZIP entries with Windows path separators participate in the same safe page order.

Web and mobile page manifests include the page processing revision. The archive content ID, page index, and revision identify a page URL that a device can reuse for one day. Older clients may omit the revision and revalidate on every request. When a client revalidates a served page, the server checks authorization and verifies the current archive before returning an empty `304 Not Modified`. This works after the shared two-minute image cache expires or the server restarts. The Android source and Mihon extension use the revision in their existing on-device cache keys.

A background worker saves verified page delivery records to SQLite. The bounded queue combines repeated requests for the same content, page index, and processing revision. The worker waits for library scans to finish before writing. When SQLite is busy, it releases the connection before retrying. If a record is missing after a restart or a full queue, a matching conditional request verifies the archive and reads the page before returning `304`.

The reader shows the saved chapter or volume title when available, with the series title as the fallback. Show known volume and chapter numbers and the filename. Separate dialogs show series metadata and file details. The bottom slider and page-number field support direct navigation. The reader's direction setting applies to the slider, arrow keys, page buttons and tap zones. **Page turn zone width** sets each edge to 0–50% of the reading area. The zones are transparent while reading and show translucent diagonal stripes in Reader settings. You can save the width with the other reader settings. The header and footer sit outside the tap zones.

Split archives, encrypted files, reflowable EPUB, and text annotations are outside the supported formats. [Current catalog support](FILE-ORGANIZATION.md#read-only-catalog)

Files in the library and import intake are eligible for reading when their format is supported. An unmatched file can open by its catalog identity while its metadata association is pending. [Import intake and association](FILE-ORGANIZATION.md#import-intake-and-association)

## Catalog filters

In the Yomifold Android and Mihon Yomi Server sources, open the filter sheet from Browse. Enter comma-separated values and prefix a value with `-` to exclude it. Categories match the publication type, saved publication format or genres. Groups use saved release tags, artists use saved art credits, and Parodies and Characters match series tags such as `Parody: Original title` and `Character: Character name`. All included values must match.

Added to Library measures the age of the newest published release. Use comparisons such as `>20d` with `h`, `d`, `w`, `m` (30 days) or `y` (365 days). Pages compares the sum of indexed pages across distinct releases in the series. Sort by title, date added or release count. Offset skips whole pages of results. **Server favorites only** uses a manual collection named **Favorites** on Yomifold Server. Filtered requests require a server with the reader filter API.

## Standalone Mihon extension

The beta extension uses the same published Library catalog, search, Latest, covers, and archive page endpoints as Yomifold Android. In Yomifold Server, use **Settings → Mihon reading access** to create or revoke the read-only token. Enter the server address and token in Mihon’s source settings. The extension keeps series and archive identities distinct per server. Yomifold Android uses its built-in source even if the extension APK is installed. [Build and test the extension](../extensions/mihon/README.md)

Qualify an extension package against supported Mihon and Yomifold Server releases. Cover first-time installation, signer trust, connection and revocation, browsing and page streaming, and an extension update that preserves local data. Cross-device progress sync remains deferred. [Roadmap](ROADMAP.md#planned-mihon-reader-extension) · [MO-022](EXPANDED-BACKLOG.md#implementation-backlog)

## Progress validation

The series page resumes the most recent unfinished file or opens the earliest unread release. Chapter and volume marks count toward this choice. The server verifies archive bytes and bounds archive entries and page sizes. Files can open from Library or Import intake while metadata is unresolved. Resume entries use the verified content ID, so a rescan after a rename or move can find the same position.

After the last page or spread, turn once more or scroll into the finish tile. Reading through the file in order and passing the last page marks it read. The tile offers **Mark as read** after a direct jump to the end. Continue with the direction-aware forward key or the next release button. The reader prefers the current release type and can switch types when verified chapter coverage lines up. Consecutively numbered volumes can follow one another when chapter coverage is unknown.

**Hide finish tile between consecutive files** goes straight to the next release after saving completion. Gaps and the end of local files always have a tile. A gap shows any confirmed missing chapters or volumes before offering the next readable file. At the end, the tile distinguishes known missing releases from unknown coverage. **Continue reading** uses the next release's saved position or its first page and reopens a gap at the finish tile. Opening a cover from this handoff does not create progress.

Reader settings offer **Single page** and **Two pages**. Two-page mode shows page 1 by itself, then displays pages 2–3, 4–5 and so on in the selected reading direction. The archive cover appears by itself when one is identified. A final unpaired page is centered. Page-number entry opens the spread that contains that page. The vertical scrollbar stays on the right in both reading directions.

Use **Viewer mode** to switch between Paged, Vertical scroll, and Horizontal scroll. Vertical scroll joins pages top to bottom. **Initial reading width** starts at 60% and can be set to 25–100% of the space inside the reader at 100% zoom. Custom pixel settings are converted using a 1,280 px reference width. Horizontal scroll joins pages in the selected reading direction. Both scroll modes reserve space using the archive's verified page dimensions and load images near the viewport. A direct page jump repositions the strip. Reading forward in order saves the page and your position within it, and Import previews continue with progress tracking off.

**Infinite vertical scroll** and **Infinite horizontal scroll** add consecutive chapters or volumes to the same scroll area. The reader prepares the next release as you approach the boundary. A compact, fixed-size card identifies the current release and the next one. Scroll past it to begin with the next cover. Passing the card can complete an in-order read, and progress in the next release begins after the cover. Gaps and the end of local files keep the full finish card. Crossing a gap requires choosing the next release.

**Settings → Reader profiles** configures Default, Manga, Webtoon and Western comics. Use **Reader profile** in the series menu to choose one for that series. Manga starts with **Use defaults** enabled and follows the entire global reader configuration. Turn it off to customize Manga. Webtoon has its own continuous vertical scrolling preset with a 60% initial reading width. Western comics has its own left-to-right paged preset. Both presets can be edited. The page-turn preview shows both tap areas at the selected width and labels them for the current reading direction.

The reader detects a profile when a series enters Library. It also checks existing Library titles, including titles you already opened, and finishes a pending check when you open the reader. It uses confirmed publication metadata and samples interior pages across the series. An inconclusive check uses Default until more files are admitted. A manual profile, including an explicit Default, takes precedence over detection.

The reader’s **Reader profile** dropdown applies and saves a choice for the whole series. Editing the fields saves those values as **Custom**. Selecting a named profile replaces the custom settings. Select **Automatic** to return to the detected profile. Changes in Import preview apply only for that session. Existing browser reader settings still supply initial values for Default until you save it.

**Fit page**, **Fit width**, **Fit height** and **Original size** apply to the whole reading canvas. The width and height modes use the space available inside the scrollbars. Use **Ctrl+wheel**, a two-finger pinch, or the `+` and `−` keys to zoom from 50% to 300% of the selected fit. Press `0` to return to 100%. The mouse wheel alone scrolls the page. On each axis, zoom follows the pointer or pinch midpoint once the image overflows the reader and uses the center while it fits. Drag with the mouse or swipe with one finger to pan an enlarged page. Turning or jumping to a new page or spread keeps the selected fit, resets zoom to 100%, and opens at the reading edge. Hiding the controls gives the page the full available viewport inside device safe areas. The reader recalculates the fit when controls return or the viewport changes.

When reading from Library or Overview, automatic progress advances when the reader turns forward through loaded consecutive pages or spreads. Opening the cover, jumping with the slider or page number, and stepping back to review a page leave the saved position intact. Resume the sequence from the last saved page to keep tracking. For a spread, the resume position is its last physical page. Import previews keep saved progress and completion intact. Overview shows up to four recent resume points from the Library, with an option to expand to twelve. Its Recently added section uses the earliest recorded Library addition for a series and also expands from four to twelve. Series without a known addition date are omitted. For series counters, a finished file counts its verified or explicitly numbered chapters once. Reopening an archive whose bytes changed creates a separate reading identity once scanned.

The server validates the account, content version and physical page on progress updates. The expanded contract adds a canonical chapter and logical anchor while preserving per-content resume. A verified correspondence can carry a position across release changes. Changed content with unresolved correspondence retains the previous anchor for review. [Logical progress and release switching](READING-CONTINUITY.md#switching-inside-the-reader)

Import opens the reader with progress tracking disabled. Other reader links can pass `doNotTrack=true` in the route query to use the same behavior. Switching releases keeps the setting for the session.

In the Web reader, **Switch release** checks the current page against a saved release. Continue at a verified position, open the saved target position, or start the target chapter or release. Set a saved layout as the series preference or switch for the current session. A chapter-only switch between saved layouts returns to the previous layout when the boundary can be verified. **Chapter fallback** can keep the requested file, use a complete verified counterpart when you open a chapter, or search a preferred list of releases in order. The reader identifies the alternate when it substitutes a verified chapter.

For a mapped page, release review sends the current mapping revision and page index in one request. The server checks the revision and resolves the current page before matching it. When you confirm, the reader opens and verifies the destination against the current files and layout.

When reading a standalone chapter outside continuous mode, the Web reader starts looking up the next chapter on the penultimate page. It can retry the lookup at the end. Reading completion still saves before continuation, and opening the next chapter verifies its file.

When a reader finishes a chapter in a saved release layout, the server verifies the chapter’s pages and correspondence. It records the mapped position and any verified canonical chapter completions in one transaction.

The authenticated native API can opt in to saved release layouts with `nativeLayouts=true` on the series endpoint. Native layout entries use owner-only `layouts` routes. The `layout-reader` endpoint exposes the same release preference as the Web reader and lists the release's segments in reading order. The segment's `switch` route returns a verified position with the target manifest revision when it can map the current page. The existing Android chapter feed and Mihon's separate export remain available.

Use server-issued revisions and idempotent update IDs as the initial synchronization design. A retry records an event once, and a stale update after reconnect cannot silently replace a newer accepted position. A deliberate backward move on the current revision remains valid. Keep resume position and completion as separate state. The exact conflict UI, download-for-offline support and progress from device-only content before it is linked to a server edition remain separate design choices. [Reader data contracts](source-audit/READER-DATA-CONTRACTS.md)

## Optional upload from a device

A client may keep its own files and explicitly send selected items to the primary. The server stages the upload, validates the archive and destination, and checks for exact duplicates and edition or coverage conflicts. Publication uses an authorized managed root and the same confirmation and revalidation rules as other imports. A completed upload leaves the original on the device. Failed or retried uploads preserve existing library files and result in at most one catalog entry and managed copy for the approved import. Local progress can be associated with a server entry after the edition, chapter and page mapping are verified. [File organization and duplicate rules](FILE-ORGANIZATION.md)

## Acceptance cases

The expanded preferences, strict fallback, in-volume range and release-switch tests are tracked with their platform requirements. [Expanded acceptance](EXPANDED-ACCEPTANCE.md)

| Scenario | Pass condition |
|---|---|
| Android, Windows and Linux handoff | Read a synthetic chapter on each platform and resume on the next with the same account. Repeat with a Windows primary and a Linux/Unraid primary. The client can stream from the server without copying the full library locally. |
| Conflicting progress and reconnect | Submit two updates from the same base revision and replay one request. Stale or repeated requests never silently overwrite newer progress. An intentional backward move from the current revision succeeds. |
| Library move or replacement | Rename or relocate the server file and verify resume survives. When a replacement has different page content, preserve the prior anchor and require a verified mapping. |
| Optional server subscriptions | Connect to two servers whose libraries share an item ID or title. Switch libraries and verify isolation of credentials, item identity and progress context. The main library still uses the primary for sync. |
| Optional device upload | Send a synthetic archive twice with an interrupted transfer in between. The server admits one copy, preserves the local original and an existing conflicting destination, and reports the importer outcome to the client. Test unauthorized and invalid uploads using disposable fixtures. |

These are product acceptance cases. Pass 22 verified a Suwayomi backup export and the Mihon wire codec. Live device handoff, subscription isolation and client uploads still need their own evidence. [Audit completion ledger](source-audit/COMPLETION-LEDGER.md)
